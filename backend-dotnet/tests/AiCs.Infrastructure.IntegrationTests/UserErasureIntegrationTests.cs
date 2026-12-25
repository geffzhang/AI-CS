using AiCs.Application.Users;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Persistence;
using AiCs.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class UserErasureIntegrationTests(PostgreSqlFixture fixture)
{
    [Theory]
    [InlineData("BeforeProjectionApply")]
    [InlineData("UserRowDeleted")]
    [InlineData("UserDataKeyDestroyed")]
    [InlineData("ReceiptWritten")]
    [InlineData("CursorAdvanced")]
    public async Task FailedProjectionTransactionRollsBackAndRestartCompletesErasure(
        string failureStage)
    {
        var interceptor = new FailingProjectionWriteInterceptor();
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString, interceptor);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var username = $"erase-{Guid.NewGuid():N}";
        var created = await commands.CreateUserAsync(username, "erase-password", "agent", ["chat"]);
        var administrator = await commands.CreateUserAsync(
            $"erase-admin-{Guid.NewGuid():N}",
            "admin-password",
            "admin",
            []);
        var retained = await commands.CreateAgentAsync(
            $"erase-retained-{Guid.NewGuid():N}",
            "retained-password");
        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.True(administrator.IsSuccess, administrator.Error?.Message);
        Assert.True(retained.IsSuccess, retained.Error?.Message);
        var aggregateId = created.Value.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cursorBeforeErase = await GetUsersCursorAsync(fixture.ConnectionString);
        interceptor.FailAtName = failureStage;

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var deletion = await commands.DeleteUserAsync(created.Value.Id, administrator.Value.Id, cancellation.Token);
        Assert.True(deletion.IsFailure);
        Assert.True(interceptor.FailureObserved);
        await host.StopAsync();

        var cursorAfterFailure = await GetUsersCursorAsync(fixture.ConnectionString);
        Assert.Equal(cursorBeforeErase, cursorAfterFailure);
        Assert.Equal(1L, await CountProjectedUserAsync(fixture.ConnectionString, created.Value.Id));
        var keyBeforeRestart = await host.Services.GetRequiredService<IAggregateDataKeyStore>()
            .GetAsync(UserAggregate.AggregateType, aggregateId, CancellationToken.None);
        Assert.True(keyBeforeRestart.IsSuccess);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(keyBeforeRestart.Value);

        await using var restarted = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var worker = restarted.Services.GetRequiredService<OrderedProjectionWorker>();
        await worker.ProcessStreamAsync(UserAggregate.IdentityStreamId);

        var query = restarted.Services.GetRequiredService<IUserQueries>();
        var result = await query.GetByIdAsync(created.Value.Id, CancellationToken.None);
        Assert.True(result.IsFailure);
        var key = await restarted.Services.GetRequiredService<IAggregateDataKeyStore>()
            .GetAsync(UserAggregate.AggregateType, aggregateId, CancellationToken.None);
        Assert.True(key.IsFailure);
        var eventVersionAfterRestart = await restarted.Services
            .GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>()
            .GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(eventVersionAfterRestart.IsSuccess, eventVersionAfterRestart.Error?.Message);
        Assert.Equal(eventVersionAfterRestart.Value, await GetUsersCursorAsync(fixture.ConnectionString));
        Assert.True((await restarted.Services.GetRequiredService<UserCommandService>()
            .AuthenticateAsync(retained.Value.Username, "retained-password", CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task CancellationAfterCommitDoesNotUndoAnUnconfirmedErasure()
    {
        var interceptor = new FailingProjectionWriteInterceptor();
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString, interceptor);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var username = $"erase-committed-{Guid.NewGuid():N}";
        var created = await commands.CreateUserAsync(username, "erase-password", "agent", ["chat"]);
        var administrator = await commands.CreateUserAsync(
            $"erase-committed-admin-{Guid.NewGuid():N}",
            "admin-password",
            "admin",
            []);
        var retained = await commands.CreateAgentAsync(
            $"erase-committed-retained-{Guid.NewGuid():N}",
            "retained-password");
        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.True(administrator.IsSuccess, administrator.Error?.Message);
        Assert.True(retained.IsSuccess, retained.Error?.Message);
        var aggregateId = created.Value.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        interceptor.FailAt = ProjectionWriteStage.TransactionCommitted;
        using var cancellation = new CancellationTokenSource();
        interceptor.OnStage = stage =>
        {
            if (stage == ProjectionWriteStage.TransactionCommitted)
            {
                cancellation.Cancel();
            }
        };
        var deletion = await commands.DeleteUserAsync(
            created.Value.Id,
            administrator.Value.Id,
            cancellation.Token);
        Assert.True(deletion.IsFailure);
        Assert.True(interceptor.FailureObserved);
        await host.StopAsync();
        Assert.Equal(0L, await CountProjectedUserAsync(fixture.ConnectionString, created.Value.Id));
        var eventVersionAfterCommit = await host.Services
            .GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>()
            .GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(eventVersionAfterCommit.IsSuccess, eventVersionAfterCommit.Error?.Message);
        Assert.Equal(eventVersionAfterCommit.Value, await GetUsersCursorAsync(fixture.ConnectionString));
        var deletedKey = await host.Services.GetRequiredService<IAggregateDataKeyStore>()
            .GetAsync(UserAggregate.AggregateType, aggregateId, CancellationToken.None);
        Assert.True(deletedKey.IsFailure);

        await using var restarted = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        await restarted.Services.GetRequiredService<OrderedProjectionWorker>()
            .ProcessStreamAsync(UserAggregate.IdentityStreamId);

        Assert.True((await restarted.Services.GetRequiredService<IUserQueries>()
            .GetByIdAsync(created.Value.Id, CancellationToken.None)).IsFailure);
        var key = await restarted.Services.GetRequiredService<IAggregateDataKeyStore>()
            .GetAsync(
                UserAggregate.AggregateType,
                aggregateId,
                CancellationToken.None);
        Assert.True(key.IsFailure);
        Assert.True((await restarted.Services.GetRequiredService<UserCommandService>()
            .AuthenticateAsync(retained.Value.Username, "retained-password", CancellationToken.None)).IsSuccess);
    }

    private static async Task<long> CountProjectedUserAsync(string connectionString, long userId)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM users WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", userId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> GetUsersCursorAsync(string connectionString)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT stream_version
            FROM projection_cursors
            WHERE projection_name = 'users' AND stream_id = 'identity'
            """,
            connection);
        var version = await command.ExecuteScalarAsync();
        Assert.IsType<long>(version);
        return (long)version;
    }

    private static async Task<long> CountUserReceiptAsync(string connectionString, Guid eventId)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM projection_event_receipts
            WHERE projection_name = 'users' AND event_id = @eventId
            """,
            connection);
        command.Parameters.AddWithValue("eventId", eventId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<bool> HasUserDataKeyAsync(UserIntegrationTestHost host, long userId)
    {
        var key = await host.Services.GetRequiredService<AiCs.Infrastructure.Security.IAggregateDataKeyStore>()
            .GetAsync(
                UserAggregate.AggregateType,
                userId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None);
        if (key.IsFailure)
        {
            return false;
        }

        System.Security.Cryptography.CryptographicOperations.ZeroMemory(key.Value);
        return true;
    }

    [Fact]
    public async Task RebuildSkipsOnlyErasedUserPayloadsAndPreservesOtherUsers()
    {
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var erased = await commands.CreateUserAsync($"erased-{Guid.NewGuid():N}", "secret-one", "agent", ["chat"]);
        var retained = await commands.CreateUserAsync($"retained-{Guid.NewGuid():N}", "secret-two", "agent", ["chat"]);
        var administrator = await commands.CreateUserAsync(
            $"rebuild-admin-{Guid.NewGuid():N}",
            "admin-password",
            "admin",
            []);
        Assert.True(erased.IsSuccess, erased.Error?.Message);
        Assert.True(retained.IsSuccess, retained.Error?.Message);
        Assert.True(administrator.IsSuccess, administrator.Error?.Message);
        Assert.True((await commands.DeleteUserAsync(erased.Value.Id, administrator.Value.Id, CancellationToken.None)).IsSuccess);
        await host.StopAsync();

        await using (var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString))
        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using (var clearUsers = new NpgsqlCommand("DELETE FROM users", connection))
            {
                await clearUsers.ExecuteNonQueryAsync();
            }

            await using (var clearReceipts = new NpgsqlCommand(
                "DELETE FROM projection_event_receipts WHERE projection_name = 'users' AND stream_id = 'identity'",
                connection))
            {
                await clearReceipts.ExecuteNonQueryAsync();
            }

            await using (var resetCursor = new NpgsqlCommand(
                """
                UPDATE projection_cursors SET stream_version = 0
                WHERE projection_name = 'users' AND stream_id = 'identity'
                """,
                connection))
            {
                await resetCursor.ExecuteNonQueryAsync();
            }
        }

        await using var restarted = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            startWorker: false);
        await restarted.Services.GetRequiredService<OrderedProjectionWorker>()
            .RebuildStreamAsync(UserAggregate.IdentityStreamId);

        var query = restarted.Services.GetRequiredService<IUserQueries>();
        Assert.True((await query.GetByIdAsync(erased.Value.Id, CancellationToken.None)).IsFailure);
        Assert.True((await query.GetByIdAsync(retained.Value.Id, CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task ErasureReplayWithoutProjectionOutsideRebuildRollsBackAndRetainsKey()
    {
        var schema = $"missing_projection_{Guid.NewGuid():N}";
        var connectionString = await CreateIsolatedSchemaConnectionStringAsync(schema);
        try
        {
            await using var host = await UserIntegrationTestHost.StartAsync(connectionString);
            var commands = host.Services.GetRequiredService<UserCommandService>();
            var created = await commands.CreateUserAsync(
                $"erase-missing-projection-{Guid.NewGuid():N}",
                "erase-password",
                "agent",
                ["chat"]);
            Assert.True(created.IsSuccess, created.Error?.Message);
            var cursorBeforeErase = await GetUsersCursorAsync(connectionString);
            await host.StopAsync();

            var repository = host.Services.GetRequiredService<IUserEventRepository>();
            var aggregate = await repository.LoadAsync(created.Value.Id, CancellationToken.None);
            Assert.True(aggregate.IsSuccess, aggregate.Error?.Message);
            var erase = aggregate.Value.Erase(DateTimeOffset.UtcNow);
            Assert.True(erase.IsSuccess, erase.Error?.Message);
            var erasedEvent = Assert.IsType<UserErasedEvent>(Assert.Single(erase.Value));
            var expectedVersion = aggregate.Value.StreamVersion - 1;
            var appended = await repository.AppendAsync(
                aggregate.Value,
                expectedVersion,
                CancellationToken.None);
            Assert.True(appended.IsSuccess, appended.Error?.Message);

            await using (var dataSource = NpgsqlDataSource.Create(connectionString))
            await using (var connection = await dataSource.OpenConnectionAsync())
            await using (var deleteProjection = new NpgsqlCommand(
                "DELETE FROM users WHERE id = @id",
                connection))
            {
                deleteProjection.Parameters.AddWithValue("id", created.Value.Id);
                Assert.Equal(1, await deleteProjection.ExecuteNonQueryAsync());
            }

            Assert.True(await HasUserDataKeyAsync(host, created.Value.Id));
            var worker = host.Services.GetRequiredService<OrderedProjectionWorker>();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => worker.ProcessStreamAsync(UserAggregate.IdentityStreamId));

            Assert.Equal(cursorBeforeErase, await GetUsersCursorAsync(connectionString));
            Assert.Equal(0L, await CountUserReceiptAsync(connectionString, erasedEvent.EventId));
            Assert.Equal(0L, await CountProjectedUserAsync(connectionString, created.Value.Id));
            Assert.True(await HasUserDataKeyAsync(host, created.Value.Id));
        }
        finally
        {
            await DropIsolatedSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task MissingKeyWithoutMatchingEraseTombstoneStopsReplay()
    {
        var schema = $"missing_key_{Guid.NewGuid():N}";
        var connectionString = await CreateIsolatedSchemaConnectionStringAsync(schema);
        try
        {
            await using var host = await UserIntegrationTestHost.StartAsync(connectionString);
            var commands = host.Services.GetRequiredService<UserCommandService>();
            var created = await commands.CreateUserAsync(
                $"missing-key-{Guid.NewGuid():N}",
                "secret",
                "agent",
                ["chat"]);
            Assert.True(created.IsSuccess, created.Error?.Message);
            await host.StopAsync();

            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            await using var connection = await dataSource.OpenConnectionAsync();
            await using (var clearUsers = new NpgsqlCommand("DELETE FROM users", connection))
            {
                await clearUsers.ExecuteNonQueryAsync();
            }

            await using (var clearReceipts = new NpgsqlCommand(
                """
                DELETE FROM projection_event_receipts
                WHERE projection_name = 'users' AND stream_id = 'identity'
                """,
                connection))
            {
                await clearReceipts.ExecuteNonQueryAsync();
            }

            await using (var resetCursor = new NpgsqlCommand(
                """
                UPDATE projection_cursors SET stream_version = 0
                WHERE projection_name = 'users' AND stream_id = 'identity'
                """,
                connection))
            {
                await resetCursor.ExecuteNonQueryAsync();
            }

            await using (var removeKey = new NpgsqlCommand(
                """
                DELETE FROM aggregate_data_keys
                WHERE aggregate_type = 'user' AND aggregate_id = @id
                """,
                connection))
            {
                removeKey.Parameters.AddWithValue(
                    "id",
                    created.Value.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await removeKey.ExecuteNonQueryAsync();
            }

            await using var restarted = await UserIntegrationTestHost.StartAsync(
                connectionString,
                startWorker: false);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restarted.Services.GetRequiredService<OrderedProjectionWorker>()
                    .ProcessStreamAsync(UserAggregate.IdentityStreamId));
        }
        finally
        {
            await DropIsolatedSchemaAsync(schema);
        }
    }

    private async Task<string> CreateIsolatedSchemaConnectionStringAsync(string schema)
    {
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
        await createSchema.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
    }

    private async Task DropIsolatedSchemaAsync(string schema)
    {
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
        await dropSchema.ExecuteNonQueryAsync();
    }

    private sealed class FailingProjectionWriteInterceptor : IProjectionWriteInterceptor
    {
        private int _failed;

        public ProjectionWriteStage? FailAt { get; set; }

        public string? FailAtName { get; set; }

        public Action<ProjectionWriteStage>? OnStage { get; set; }

        public bool FailureObserved => Volatile.Read(ref _failed) > 0;

        public Task AfterWriteAsync(
            ProjectionWriteStage stage,
            string projectionName,
            string streamId,
            long streamVersion,
            CancellationToken cancellationToken)
        {
            OnStage?.Invoke(stage);
            if (FailAt == stage || string.Equals(FailAtName, stage.ToString(), StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _failed);
                throw new InvalidOperationException("Injected projection write failure.");
            }

            return Task.CompletedTask;
        }
    }
}
