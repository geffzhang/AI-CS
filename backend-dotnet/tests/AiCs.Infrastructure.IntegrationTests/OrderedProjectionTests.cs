using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using System.Text.Json.Serialization;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class OrderedProjectionTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task OnlyOwnersProcessRebuildAndConfirmPersistedStreams()
    {
        var first = new ScopedProjection("first", "conversation:123");
        var second = new ScopedProjection("second", "conversation:456");
        await using var services = await CreateServicesAsync(await fixture.CreateIsolatedDatabaseAsync(), null, first, second);
        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        string[] unmatched = ["conversation:0", "conversation:-1", "conversation:abc", "identity-extra"];
        foreach (var id in unmatched.Append(first.StreamId).Append(second.StreamId))
        {
            await AppendAsync(services, id, new ProjectionTestEvent(id, 1, "first"));
        }

        foreach (var id in unmatched.Append(first.StreamId))
        {
            await worker.ProcessStreamAsync(id);
            await worker.RecoverStreamAsync(id);
            await worker.RebuildStreamAsync(id);
        }

        Assert.Empty(second.Applied);
        Assert.Empty(second.Resets);
        await worker.RecoverAllStreamsAsync();
        Assert.Equal([first.StreamId, first.StreamId], first.Applied);
        Assert.Equal([first.StreamId], first.Resets);
        Assert.Equal([second.StreamId], second.Applied);
        Assert.Empty(second.Resets);

        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            """
            SELECT projection_name, stream_id FROM projection_cursors
            UNION ALL
            SELECT projection_name, stream_id FROM projection_event_receipts
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string Name, string Stream)>();
        while (await reader.ReadAsync())
        {
            if (reader.GetString(0) is "first" or "second")
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        Assert.Equal(4, rows.Count);
        Assert.Equal(2, rows.Count(row => row == (first.Name, first.StreamId)));
        Assert.Equal(2, rows.Count(row => row == (second.Name, second.StreamId)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await services.GetRequiredService<ProjectionBarrier>().WaitAsync(second.StreamId, 1, timeout.Token);
        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    [Fact]
    public async Task RecoveryChecksLaterOwnersEvenWhenFirstCursorIsCurrent()
    {
        var id = $"shared-{Guid.NewGuid():N}";
        var current = new ScopedProjection("current", id);
        var missing = new ScopedProjection("missing", id, needsRebuild: true);
        await using var initial = await CreateServicesAsync(fixture.ConnectionString, null, current);
        await AppendAsync(initial, id, new ProjectionTestEvent(id, 1, "first"));
        await initial.GetRequiredService<OrderedProjectionWorker>().ProcessStreamAsync(id);

        await using var restarted = await CreateServicesAsync(fixture.ConnectionString, null, current, missing);
        await restarted.GetRequiredService<OrderedProjectionWorker>().RecoverStreamAsync(id);
        Assert.Equal([id], missing.Resets);
        Assert.Equal([id], missing.Applied);
        Assert.Empty(current.Resets);
        Assert.Equal([id], current.Applied);
    }

    [Fact]
    public async Task CompetingWorkersApplyEachVersionOnce()
    {
        await using var first = await CreateServicesAsync(fixture.ConnectionString);
        await using var second = await CreateServicesAsync(fixture.ConnectionString);
        var streamId = $"projection-{Guid.NewGuid():N}";
        await AppendAsync(
            first,
            streamId,
            new ProjectionTestEvent(streamId, 1, "first"),
            new ProjectionTestEvent(streamId, 2, "second"));

        var firstWorker = first.GetRequiredService<OrderedProjectionWorker>();
        var secondWorker = second.GetRequiredService<OrderedProjectionWorker>();
        await Task.WhenAll(
            firstWorker.ProcessStreamAsync(streamId),
            secondWorker.ProcessStreamAsync(streamId));

        Assert.Equal(new long[] { 1, 2 }, await ReadProjectionVersionsAsync(first, streamId));
        Assert.Equal(2, await ReadCursorAsync(first, streamId));
        Assert.Equal(2, await ReadReceiptCountAsync(first, streamId));
    }

    [Fact]
    public async Task MatchingReceiptSkipsPriorProjectionEffectAndAdvancesCursor()
    {
        await using var services = await CreateServicesAsync(fixture.ConnectionString);
        var streamId = $"projection-duplicate-{Guid.NewGuid():N}";
        var domainEvent = new ProjectionTestEvent(streamId, 1, "already-applied");
        await AppendAsync(services, streamId, domainEvent);
        var storedEvent = await ReadStoredEventAsync(services, streamId);
        await SeedPriorProjectionEffectAndReceiptAsync(
            services,
            streamId,
            storedEvent.EventId,
            storedEvent.EventId,
            "already-applied");

        Assert.Equal(0, await ReadCursorAsync(services, streamId));

        await services.GetRequiredService<OrderedProjectionWorker>().ProcessStreamAsync(streamId);

        Assert.Equal(new long[] { 1 }, await ReadProjectionVersionsAsync(services, streamId));
        Assert.Equal(
            new ProjectionRow(storedEvent.EventId, 1, "already-applied"),
            await ReadProjectionRowAsync(services, streamId, 1));
        Assert.Equal(1, await ReadCursorAsync(services, streamId));
        Assert.Equal(1, await ReadReceiptCountAsync(services, streamId));
        Assert.Equal(
            new ProjectionReceipt("integration-test", storedEvent.EventId, streamId, 1),
            await ReadProjectionReceiptAsync(services, streamId));
    }

    [Fact]
    public async Task ReceiptWithDifferentEventIdFailsAndPreservesProjectionState()
    {
        await using var services = await CreateServicesAsync(fixture.ConnectionString);
        var streamId = $"projection-receipt-mismatch-{Guid.NewGuid():N}";
        var domainEvent = new ProjectionTestEvent(streamId, 1, "already-applied");
        await AppendAsync(services, streamId, domainEvent);
        var storedEvent = await ReadStoredEventAsync(services, streamId);
        var mismatchedReceiptEventId = Guid.NewGuid();
        Assert.NotEqual(storedEvent.EventId, mismatchedReceiptEventId);
        await SeedPriorProjectionEffectAndReceiptAsync(
            services,
            streamId,
            storedEvent.EventId,
            mismatchedReceiptEventId,
            "already-applied");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<OrderedProjectionWorker>().ProcessStreamAsync(streamId));

        Assert.Contains("Projection receipt mismatch", exception.Message, StringComparison.Ordinal);
        Assert.Equal(new long[] { 1 }, await ReadProjectionVersionsAsync(services, streamId));
        Assert.Equal(
            new ProjectionRow(storedEvent.EventId, 1, "already-applied"),
            await ReadProjectionRowAsync(services, streamId, 1));
        Assert.Equal(0, await ReadCursorAsync(services, streamId));
        Assert.Equal(1, await ReadReceiptCountAsync(services, streamId));
        Assert.Equal(
            new ProjectionReceipt("integration-test", mismatchedReceiptEventId, streamId, 1),
            await ReadProjectionReceiptAsync(services, streamId));
    }

    [Fact]
    public async Task VersionGapStopsProgressWithoutApplyingLaterEvents()
    {
        await using var services = await CreateServicesAsync(fixture.ConnectionString);
        var streamId = $"projection-gap-{Guid.NewGuid():N}";
        await AppendAsync(
            services,
            streamId,
            new ProjectionTestEvent(streamId, 3, "third"),
            new ProjectionTestEvent(streamId, 1, "first"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<OrderedProjectionWorker>().ProcessStreamAsync(streamId));

        Assert.Empty(await ReadProjectionVersionsAsync(services, streamId));
        Assert.Equal(0, await ReadCursorAsync(services, streamId));
        Assert.Equal(0, await ReadReceiptCountAsync(services, streamId));
    }

    [Theory]
    [InlineData(ProjectionWriteStage.ProjectionApplied)]
    [InlineData(ProjectionWriteStage.ReceiptWritten)]
    [InlineData(ProjectionWriteStage.CursorAdvanced)]
    public async Task FailureAfterAnyTransactionalWriteRollsBackProjectionReceiptAndCursor(
        ProjectionWriteStage failureStage)
    {
        await using var services = await CreateServicesAsync(
            fixture.ConnectionString,
            new ThrowingProjectionWriteInterceptor(failureStage));
        var streamId = $"projection-rollback-{Guid.NewGuid():N}";
        await AppendAsync(services, streamId, new ProjectionTestEvent(streamId, 1, "first"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<OrderedProjectionWorker>().ProcessStreamAsync(streamId));

        Assert.Empty(await ReadProjectionVersionsAsync(services, streamId));
        Assert.Equal(0, await ReadCursorAsync(services, streamId));
        Assert.Equal(0, await ReadReceiptCountAsync(services, streamId));
    }

    [Fact]
    public async Task NewWorkerRecoversAfterFailedTransactionAndRestart()
    {
        var streamId = $"projection-restart-{Guid.NewGuid():N}";
        await using (var failed = await CreateServicesAsync(
            fixture.ConnectionString,
            new ThrowingProjectionWriteInterceptor(ProjectionWriteStage.ReceiptWritten)))
        {
            await AppendAsync(failed, streamId, new ProjectionTestEvent(streamId, 1, "first"));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => failed.GetRequiredService<OrderedProjectionWorker>().ProcessStreamAsync(streamId));
        }

        await using var restarted = await CreateServicesAsync(fixture.ConnectionString);
        await restarted.GetRequiredService<OrderedProjectionWorker>().ProcessStreamAsync(streamId);

        Assert.Equal(new long[] { 1 }, await ReadProjectionVersionsAsync(restarted, streamId));
        Assert.Equal(1, await ReadCursorAsync(restarted, streamId));
        Assert.Equal(1, await ReadReceiptCountAsync(restarted, streamId));
    }

    [Fact]
    public async Task BarrierReadsPersistedCursorWithoutANotification()
    {
        await using var services = await CreateServicesAsync(fixture.ConnectionString);
        var streamId = $"projection-barrier-{Guid.NewGuid():N}";
        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        await worker.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await AppendAsync(services, streamId, new ProjectionTestEvent(streamId, 1, "first"));
            var result = await services.GetRequiredService<ProjectionBarrier>()
                .WaitAsync(streamId, 1, timeout.Token);

            Assert.True(result.IsSuccess, result.Error?.Message);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CancelledBarrierReportsAppendedButUnconfirmedProjection()
    {
        await using var services = await CreateServicesAsync(fixture.ConnectionString);
        var streamId = $"projection-cancelled-{Guid.NewGuid():N}";
        await AppendAsync(services, streamId, new ProjectionTestEvent(streamId, 1, "first"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await services.GetRequiredService<ProjectionBarrier>()
            .WaitAsync(streamId, 1, cancellation.Token);

        Assert.True(result.IsFailure);
        Assert.Contains("appended", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not confirmed", result.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ServiceProvider> CreateServicesAsync(
        string connectionString,
        IProjectionWriteInterceptor? writeInterceptor = null,
        params IOrderedProjection[] projections)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAiCsInfrastructure(connectionString, typeof(ProjectionTestEvent));
        if (projections.Length == 0)
        {
            services.AddSingleton<IOrderedProjection, ProjectionTestProjection>();
        }
        else
        {
            services.RemoveAll<IOrderedProjection>();
            foreach (var projection in projections)
            {
                services.AddSingleton(projection);
            }
        }
        if (writeInterceptor is not null)
        {
            services.Replace(ServiceDescriptor.Singleton(writeInterceptor));
        }

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<DatabaseInitializer>().InitializeAsync();
        await using var connection = await provider.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS projection_test_events (
                stream_id text NOT NULL,
                stream_version bigint NOT NULL,
                event_id uuid NOT NULL,
                value text NOT NULL,
                PRIMARY KEY (stream_id, stream_version)
            )
            """,
            connection);
        await command.ExecuteNonQueryAsync();
        return provider;
    }

    private static async Task AppendAsync(ServiceProvider services, string streamId, params IDomainEvent[] events)
    {
        var result = await services.GetRequiredService<IEventStore>().AppendEventsAsync(streamId, events, 0);
        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    private static async Task<IDomainEvent> ReadStoredEventAsync(ServiceProvider services, string streamId)
    {
        var result = await services.GetRequiredService<IEventStore>()
            .GetEventsInRangeAsync(streamId, 1, 1);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return Assert.Single(result.Value);
    }

    private static async Task SeedPriorProjectionEffectAndReceiptAsync(
        ServiceProvider services,
        string streamId,
        Guid effectEventId,
        Guid receiptEventId,
        string value)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO projection_test_events(stream_id, stream_version, event_id, value)
            VALUES (@streamId, 1, @effectEventId, @value);
            INSERT INTO projection_event_receipts(projection_name, event_id, stream_id, stream_version)
            VALUES ('integration-test', @receiptEventId, @streamId, 1);
            INSERT INTO projection_cursors(projection_name, stream_id, stream_version)
            VALUES ('integration-test', @streamId, 0)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("streamId", streamId);
        command.Parameters.AddWithValue("effectEventId", effectEventId);
        command.Parameters.AddWithValue("receiptEventId", receiptEventId);
        command.Parameters.AddWithValue("value", value);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task<long[]> ReadProjectionVersionsAsync(ServiceProvider services, string streamId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT stream_version FROM projection_test_events WHERE stream_id = @streamId ORDER BY stream_version",
            connection);
        command.Parameters.AddWithValue("streamId", streamId);
        await using var reader = await command.ExecuteReaderAsync();
        var versions = new List<long>();
        while (await reader.ReadAsync())
        {
            versions.Add(reader.GetInt64(0));
        }

        return versions.ToArray();
    }

    private static async Task<ProjectionRow?> ReadProjectionRowAsync(
        ServiceProvider services,
        string streamId,
        long streamVersion)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT event_id, stream_version, value
            FROM projection_test_events
            WHERE stream_id = @streamId AND stream_version = @streamVersion
            """,
            connection);
        command.Parameters.AddWithValue("streamId", streamId);
        command.Parameters.AddWithValue("streamVersion", streamVersion);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new ProjectionRow(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2))
            : null;
    }

    private static async Task<long> ReadCursorAsync(ServiceProvider services, string streamId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT COALESCE((
                SELECT stream_version
                FROM projection_cursors
                WHERE projection_name = 'integration-test' AND stream_id = @streamId
            ), 0)
            """,
            connection);
        command.Parameters.AddWithValue("streamId", streamId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<ProjectionReceipt?> ReadProjectionReceiptAsync(
        ServiceProvider services,
        string streamId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT projection_name, event_id, stream_id, stream_version
            FROM projection_event_receipts
            WHERE projection_name = 'integration-test' AND stream_id = @streamId
            """,
            connection);
        command.Parameters.AddWithValue("streamId", streamId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new ProjectionReceipt(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3))
            : null;
    }

    private static async Task<long> ReadReceiptCountAsync(ServiceProvider services, string streamId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM projection_event_receipts
            WHERE projection_name = 'integration-test' AND stream_id = @streamId
            """,
            connection);
        command.Parameters.AddWithValue("streamId", streamId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed record ProjectionRow(Guid EventId, long StreamVersion, string Value);

    private sealed record ProjectionReceipt(
        string ProjectionName,
        Guid EventId,
        string StreamId,
        long StreamVersion);

    private sealed class ScopedProjection(string name, string streamId, bool needsRebuild = false)
        : IRebuildableOrderedProjection
    {
        public string Name => name;
        public string StreamId => streamId;
        public List<string> Applied { get; } = [];
        public List<string> Resets { get; } = [];
        public bool HandlesStream(string id) => id == StreamId;
        public bool RequiresTombstoneAwareRebuild(IReadOnlyList<IDomainEvent> events) => needsRebuild;
        public void CompleteRebuild() { }

        public Task ResetAsync(IReadOnlyList<IDomainEvent> events, NpgsqlConnection connection,
            NpgsqlTransaction transaction, CancellationToken cancellationToken)
        {
            Resets.Add(Assert.Single(events).AggregateId);
            return Task.CompletedTask;
        }

        public Task ApplyAsync(IDomainEvent domainEvent, NpgsqlConnection connection,
            NpgsqlTransaction transaction, CancellationToken cancellationToken)
        {
            Applied.Add(domainEvent.AggregateId);
            return Task.CompletedTask;
        }
    }

    private sealed class ProjectionTestProjection : IOrderedProjection
    {
        public string Name => "integration-test";

        public bool HandlesStream(string streamId) => streamId.StartsWith("projection-", StringComparison.Ordinal);

        public async Task ApplyAsync(
            IDomainEvent domainEvent,
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken)
        {
            if (domainEvent is not ProjectionTestEvent testEvent)
            {
                return;
            }

            await using var command = new NpgsqlCommand(
                """
                INSERT INTO projection_test_events(stream_id, stream_version, event_id, value)
                VALUES (@streamId, @streamVersion, @eventId, @value)
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("streamId", testEvent.AggregateId);
            command.Parameters.AddWithValue("streamVersion", testEvent.AggregateVersion);
            command.Parameters.AddWithValue("eventId", testEvent.EventId);
            command.Parameters.AddWithValue("value", testEvent.Value);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private sealed class ThrowingProjectionWriteInterceptor(ProjectionWriteStage failureStage)
        : IProjectionWriteInterceptor
    {
        public Task AfterWriteAsync(
            ProjectionWriteStage stage,
            string projectionName,
            string streamId,
            long streamVersion,
            CancellationToken cancellationToken)
        {
            if (stage == failureStage)
            {
                throw new InvalidOperationException($"Injected failure after {stage}.");
            }

            return Task.CompletedTask;
        }
    }

    public sealed class ProjectionTestEvent : DomainEventBase
    {
        public ProjectionTestEvent(string aggregateId, long aggregateVersion, string value)
            : base(aggregateId, "projection-test", aggregateVersion)
        {
            Value = value;
        }

        [JsonConstructor]
        public ProjectionTestEvent(
            Guid eventId,
            string aggregateId,
            string aggregateType,
            DateTimeOffset occurredOn,
            long aggregateVersion,
            int eventVersion,
            string value)
            : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
        {
            Value = value;
        }

        public string Value { get; }
    }
}
