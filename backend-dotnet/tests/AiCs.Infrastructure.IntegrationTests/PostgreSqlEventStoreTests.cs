using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.Json.Serialization;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class PostgreSqlEventStoreTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task InitializesAnEmptyProjectionAndAppendsEventsWithOptimisticConcurrency()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync();
        await using var services = CreateServices(connectionString);
        await services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
        var eventStore = services.GetRequiredService<IEventStore>();

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using (var countCommand = new NpgsqlCommand("SELECT count(*) FROM users", connection))
        {
            Assert.Equal(0L, (long)(await countCommand.ExecuteScalarAsync())!);
        }

        await using (var legacyTablesCommand = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM information_schema.tables
            WHERE table_schema = current_schema()
                AND (table_name ILIKE '%mysql%' OR table_name ILIKE '%milvus%')
            """,
            connection))
        {
            Assert.Equal(0L, (long)(await legacyTablesCommand.ExecuteScalarAsync())!);
        }

        var streamId = $"integration-{Guid.NewGuid():N}";
        var first = new IntegrationTestEvent(streamId, 1, "first");
        var append = await eventStore.AppendEventsAsync(streamId, [first], 0);
        Assert.True(append.IsSuccess, append.Error?.Message);

        await using (var storedCountCommand = new NpgsqlCommand(
            "SELECT count(*) FROM event_store WHERE stream_id = @streamId",
            connection))
        {
            storedCountCommand.Parameters.AddWithValue("streamId", streamId);
            Assert.Equal(1L, (long)(await storedCountCommand.ExecuteScalarAsync())!);
        }
        var staleAppend = await eventStore.AppendEventsAsync(
            streamId,
            [new IntegrationTestEvent(streamId, 2, "stale")],
            0);
        Assert.True(staleAppend.IsFailure);

        var version = await eventStore.GetVersionAsync(streamId);
        Assert.True(version.IsSuccess, version.Error?.Message);
        Assert.Equal(1, version.Value);

        var read = await eventStore.GetEventsInRangeAsync(streamId, 1, 1);
        Assert.True(read.IsSuccess, read.Error?.Message);
        var events = Assert.IsAssignableFrom<IReadOnlyList<IDomainEvent>>(read.Value);
        var persisted = Assert.IsType<IntegrationTestEvent>(Assert.Single(events));
        Assert.Equal("first", persisted.Value);
    }

    [Fact]
    public async Task ConcurrentIndependentConnectionsCannotAppendTheSameExpectedVersion()
    {
        await using var firstServices = CreateServices(fixture.ConnectionString);
        await using var secondServices = CreateServices(fixture.ConnectionString);
        await firstServices.GetRequiredService<DatabaseInitializer>().InitializeAsync();

        var streamId = $"concurrent-{Guid.NewGuid():N}";
        var firstStore = firstServices.GetRequiredService<IEventStore>();
        var secondStore = secondServices.GetRequiredService<IEventStore>();
        var firstAppend = firstStore.AppendEventsAsync(
            streamId,
            [new IntegrationTestEvent(streamId, 1, "first")],
            0);
        var secondAppend = secondStore.AppendEventsAsync(
            streamId,
            [new IntegrationTestEvent(streamId, 1, "second")],
            0);

        var results = await Task.WhenAll(firstAppend, secondAppend);

        Assert.Single(results, result => result.IsSuccess);
        Assert.Single(results, result => result.IsFailure);
        var version = await firstStore.GetVersionAsync(streamId);
        Assert.True(version.IsSuccess, version.Error?.Message);
        Assert.Equal(1, version.Value);
    }

    private static ServiceProvider CreateServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAiCsInfrastructure(connectionString, typeof(IntegrationTestEvent));
        return services.BuildServiceProvider();
    }

    public sealed class IntegrationTestEvent : DomainEventBase
    {
        public IntegrationTestEvent(string aggregateId, long aggregateVersion, string value)
            : base(aggregateId, "integration-test", aggregateVersion)
        {
            Value = value;
        }

        [JsonConstructor]
        public IntegrationTestEvent(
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
