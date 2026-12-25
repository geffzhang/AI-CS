using AiCs.Application.Users;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class UserProjectionRestartTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task UserProjectionAndCredentialsRemainVisibleAfterWorkerRestartAndDuplicateReplay()
    {
        var username = $"restart-{Guid.NewGuid():N}";
        const string password = "integration-password";
        long userId;

        await using (var first = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString))
        {
            var create = await first.Services.GetRequiredService<UserCommandService>()
                .CreateUserAsync(username, password, "agent", ["chat"]);

            Assert.True(create.IsSuccess, create.Error?.Message);
            userId = create.Value.Id;
            await first.StopAsync();
        }

        await using var restarted = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var query = restarted.Services.GetRequiredService<IUserQueries>();
        var credentials = await query.FindCredentialsByUsernameAsync(username, CancellationToken.None);
        Assert.True(credentials.IsSuccess, credentials.Error?.Message);
        Assert.Equal(userId, credentials.Value.Id);
        Assert.True(BCrypt.Net.BCrypt.Verify(password, credentials.Value.PasswordHash));
        Assert.True((await restarted.Services.GetRequiredService<UserCommandService>()
            .AuthenticateAsync(username, password)).IsSuccess);

        var worker = restarted.Services.GetRequiredService<OrderedProjectionWorker>();
        await worker.ProcessStreamAsync(UserAggregate.IdentityStreamId);

        var visible = await query.GetByIdAsync(userId, CancellationToken.None);
        Assert.True(visible.IsSuccess, visible.Error?.Message);
        Assert.Equal(username, visible.Value.Username);
        Assert.DoesNotContain("PasswordHash", string.Join(',', typeof(UserSummary).GetProperties().Select(property => property.Name)));
    }

    [Fact]
    public async Task AppendedCreationRecoversAfterUnconfirmedResponseWithTwoWorkersAndEncryptedPayload()
    {
        var username = $"recovery-{Guid.NewGuid():N}";
        const string password = "recovery-password";
        long userId;
        await using (var crashed = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            startWorker: false))
        {
            var eventStore = crashed.Services.GetRequiredService<IEventStore>();
            var previousVersion = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
            Assert.True(previousVersion.IsSuccess, previousVersion.Error?.Message);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var createTask = crashed.Services.GetRequiredService<UserCommandService>()
                .CreateUserAsync(username, password, "agent", ["chat"], cancellationToken: cancellation.Token);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var appendedVersion = 0L;
            while (DateTime.UtcNow < deadline)
            {
                var version = await eventStore.GetVersionAsync(
                    UserAggregate.IdentityStreamId,
                    cancellation.Token);
                if (version.IsFailure)
                {
                    Assert.Fail(version.Error.Message);
                }

                if (version.Value > previousVersion.Value)
                {
                    appendedVersion = version.Value;
                    break;
                }

                await Task.Delay(25, cancellation.Token);
            }

            Assert.True(appendedVersion > 0, "The identity event was not appended before the deadline.");
            Assert.Equal(previousVersion.Value + 1, appendedVersion);
            cancellation.Cancel();
            var unconfirmed = await createTask;
            Assert.True(unconfirmed.IsFailure);

            var storedEvents = await eventStore.GetEventsInRangeAsync(
                UserAggregate.IdentityStreamId,
                appendedVersion,
                appendedVersion,
                CancellationToken.None);
            Assert.True(storedEvents.IsSuccess, storedEvents.Error?.Message);
            var created = Assert.IsType<UserCreatedEvent>(Assert.Single(storedEvents.Value));
            userId = created.UserId;
            var persistedJson = System.Text.Json.JsonSerializer.Serialize(created);
            Assert.DoesNotContain(username, persistedJson, StringComparison.Ordinal);
            Assert.DoesNotContain(password, persistedJson, StringComparison.Ordinal);
        }

        await using var first = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            startWorker: false);
        await using var second = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            startWorker: false);
        var firstWorker = first.Services.GetRequiredService<OrderedProjectionWorker>();
        var secondWorker = second.Services.GetRequiredService<OrderedProjectionWorker>();
        await Task.WhenAll(
            firstWorker.ProcessStreamAsync(UserAggregate.IdentityStreamId),
            secondWorker.ProcessStreamAsync(UserAggregate.IdentityStreamId));

        var credentials = await first.Services.GetRequiredService<IUserQueries>()
            .FindCredentialsByUsernameAsync(username, CancellationToken.None);
        Assert.True(credentials.IsSuccess, credentials.Error?.Message);
        Assert.Equal(userId, credentials.Value.Id);
        Assert.True(BCrypt.Net.BCrypt.Verify(password, credentials.Value.PasswordHash));
        await firstWorker.ProcessStreamAsync(UserAggregate.IdentityStreamId);
        Assert.True((await first.Services.GetRequiredService<UserCommandService>()
            .AuthenticateAsync(username, password)).IsSuccess);
    }

    [Fact]
    public async Task NonContiguousPerUserVersionFailsReplayWithoutAdvancingProjectionState()
    {
        var schema = $"invalid_user_history_{Guid.NewGuid():N}";
        var connectionString = await CreateIsolatedSchemaConnectionStringAsync(schema);
        try
        {
            await using var host = await UserIntegrationTestHost.StartAsync(connectionString);
            var username = $"invalid-user-history-{Guid.NewGuid():N}";
            var created = await host.Services.GetRequiredService<UserCommandService>()
                .CreateUserAsync(username, "history-password", "agent", ["chat"]);
            Assert.True(created.IsSuccess, created.Error?.Message);
            await host.StopAsync();

            var eventStore = host.Services.GetRequiredService<IEventStore>();
            var streamVersion = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
            Assert.True(streamVersion.IsSuccess, streamVersion.Error?.Message);
            var cursorBefore = await ReadUsersCursorAsync(connectionString);
            var receiptsBefore = await ReadUsersReceiptCountAsync(connectionString);
            var malformed = new UserProfileUpdatedEvent(
                created.Value.Id,
                userVersion: 3,
                aggregateVersion: streamVersion.Value + 1,
                DateTimeOffset.UtcNow,
                new ProtectedPayload(1, "AA==", "AA==", "AA=="));

            var append = await eventStore.AppendEventsAsync(
                UserAggregate.IdentityStreamId,
                [malformed],
                streamVersion.Value,
                CancellationToken.None);
            Assert.True(append.IsSuccess, append.Error?.Message);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.Services.GetRequiredService<OrderedProjectionWorker>()
                    .ProcessStreamAsync(UserAggregate.IdentityStreamId));

            Assert.Contains("per-user version", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(cursorBefore, await ReadUsersCursorAsync(connectionString));
            Assert.Equal(receiptsBefore, await ReadUsersReceiptCountAsync(connectionString));
            Assert.Equal(1L, await ReadProjectedUserVersionAsync(connectionString, created.Value.Id));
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

    private static async Task<long> ReadUsersCursorAsync(string connectionString)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT stream_version FROM projection_cursors
            WHERE projection_name = 'users' AND stream_id = 'identity'
            """,
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> ReadUsersReceiptCountAsync(string connectionString)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM projection_event_receipts
            WHERE projection_name = 'users' AND stream_id = 'identity'
            """,
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> ReadProjectedUserVersionAsync(string connectionString, long userId)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT aggregate_version FROM users WHERE id = @id",
            connection);
        command.Parameters.AddWithValue("id", userId);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
