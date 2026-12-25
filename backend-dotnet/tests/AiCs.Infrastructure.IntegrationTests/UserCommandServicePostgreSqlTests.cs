using AiCs.Application.Users;
using AiCs.Domain.Users;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class UserCommandServicePostgreSqlTests(PostgreSqlFixture fixture)
{
    [Theory]
    [InlineData("same-name", "SAME-NAME")]
    [InlineData("resume", "résumé")]
    public async Task ConcurrentEquivalentUsernamesCreateOneEventProjectionAndKey(
        string firstName,
        string secondName)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var firstUsername = $"{firstName}-{suffix}";
        var secondUsername = $"{secondName}-{suffix}";
        var snapshots = new MatchingSnapshotBarrier(2);
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection> configureRepository =
            services => UserEventRepositoryTestDecorators.DecorateUserEventRepository(
                services,
                (_, inner) => new DelegatingUserEventRepository(
                    inner,
                    afterSnapshot: (username, snapshot, cancellationToken) =>
                        username is not null && username.EndsWith(suffix, StringComparison.Ordinal)
                            ? snapshots.WaitForMatchingHeadAsync(snapshot.StreamVersion, cancellationToken)
                            : Task.CompletedTask));
        await using var first = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            configureServices: configureRepository);
        await using var second = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            configureServices: configureRepository);
        var firstCommand = first.Services.GetRequiredService<UserCommandService>();
        var secondCommand = second.Services.GetRequiredService<UserCommandService>();
        var firstEventStore = first.Services.GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>();
        var versionBefore = await firstEventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(versionBefore.IsSuccess, versionBefore.Error?.Message);

        var results = await Task.WhenAll(
            firstCommand.CreateUserAsync(firstUsername, "password-one", "agent", ["chat"]),
            secondCommand.CreateUserAsync(secondUsername, "password-two", "agent", ["chat"]));

        Assert.True(snapshots.SameHead, "Both first write snapshots must observe the same identity stream head.");
        var winner = Assert.Single(results, result => result.IsSuccess).Value;
        var loser = Assert.Single(results, result => result.IsFailure);
        Assert.Equal("user.username_exists", loser.Error.Code);
        var versionAfter = await firstEventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(versionAfter.IsSuccess, versionAfter.Error?.Message);
        Assert.Equal(versionBefore.Value + 1, versionAfter.Value);

        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var userCount = new NpgsqlCommand(
            "SELECT count(*) FROM users WHERE username = @firstUsername OR username = @secondUsername",
            connection);
        userCount.Parameters.AddWithValue("firstUsername", firstUsername);
        userCount.Parameters.AddWithValue("secondUsername", secondUsername);
        Assert.Equal(1L, (long)(await userCount.ExecuteScalarAsync())!);

        await using var keyCount = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM aggregate_data_keys AS keys
            INNER JOIN users AS user_record
                ON keys.aggregate_type = 'user'
                AND keys.aggregate_id = user_record.id::text
            WHERE user_record.username = @firstUsername OR user_record.username = @secondUsername
            """,
            connection);
        keyCount.Parameters.AddWithValue("firstUsername", firstUsername);
        keyCount.Parameters.AddWithValue("secondUsername", secondUsername);
        Assert.Equal(1L, (long)(await keyCount.ExecuteScalarAsync())!);
        var credential = await first.Services.GetRequiredService<IUserQueries>()
            .FindCredentialsByUsernameAsync(winner.Username, CancellationToken.None);
        Assert.True(credential.IsSuccess, credential.Error?.Message);
    }

    [Fact]
    public async Task AdminPermissionsOnlyPatchDoesNotAppendOrPersistAgentPermissions()
    {
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var queries = host.Services.GetRequiredService<IUserQueries>();
        var eventStore = host.Services.GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>();
        var created = await commands.CreateUserAsync(
            $"admin-permissions-{Guid.NewGuid():N}",
            "admin-password",
            "admin",
            []);
        Assert.True(created.IsSuccess, created.Error?.Message);
        var streamBefore = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(streamBefore.IsSuccess, streamBefore.Error?.Message);
        var adminPermissions = new[]
        {
            "analytics", "chat", "faqs", "kb_test", "knowledge", "logs", "prompts", "settings", "users"
        };

        var update = await commands.UpdateUserAsync(
            created.Value.Id,
            new UserUpdateRequest(Permissions: ["chat"]));

        Assert.True(update.IsSuccess, update.Error?.Message);
        Assert.Equal(adminPermissions, update.Value.Permissions);
        var effective = await queries.GetByIdAsync(created.Value.Id, CancellationToken.None);
        Assert.True(effective.IsSuccess, effective.Error?.Message);
        Assert.Equal(adminPermissions, effective.Value.Permissions);

        var streamAfter = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(streamAfter.IsSuccess, streamAfter.Error?.Message);
        Assert.Equal(streamBefore.Value, streamAfter.Value);
        Assert.Equal(1L, await ReadStoredAggregateVersionAsync(fixture.ConnectionString, created.Value.Id));
        Assert.Equal("[]", await ReadStoredPermissionsAsync(fixture.ConnectionString, created.Value.Id));
    }

    [Fact]
    public async Task AppendReceiptLostAfterCommitIsReconciledWithoutDuplicateAppendOrKeyCleanup()
    {
        AppendThenFailureEventStoreProxy? proxy = null;
        await using var host = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            configureServices: services => UserEventRepositoryTestDecorators.DecorateEventStore(
                services,
                (_, inner) =>
                {
                    var wrapped = (AppendThenFailureEventStoreProxy)(object)AppendThenFailureEventStoreProxy.Wrap(inner);
                    proxy = wrapped;
                    return (Compendium.Abstractions.EventSourcing.IEventStore)(object)wrapped;
                }));
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var eventStore = host.Services.GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>();
        var versionBefore = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(versionBefore.IsSuccess, versionBefore.Error?.Message);

        var created = await commands.CreateUserAsync(
            $"lost-receipt-{Guid.NewGuid():N}",
            "lost-receipt-password",
            "agent",
            ["chat"]);

        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.NotNull(proxy);
        Assert.True(proxy.FailureInjected);
        var versionAfter = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(versionAfter.IsSuccess, versionAfter.Error?.Message);
        Assert.Equal(versionBefore.Value + 1, versionAfter.Value);
        Assert.Equal(1L, await CountUserRowsAsync(fixture.ConnectionString, created.Value.Id));
        Assert.Equal(1L, await CountUserKeysAsync(fixture.ConnectionString, created.Value.Id));
        Assert.True((await host.Services.GetRequiredService<IUserQueries>()
            .GetByIdAsync(created.Value.Id, CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task StaleAdminCannotDeleteAfterDemotionButCurrentAdminCan()
    {
        await using var authorityHost = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var authorityCommands = authorityHost.Services.GetRequiredService<UserCommandService>();
        var staleAdmin = await authorityCommands.CreateUserAsync(
            $"stale-delete-admin-{Guid.NewGuid():N}",
            "stale-admin-password",
            "admin",
            []);
        var currentAdmin = await authorityCommands.CreateUserAsync(
            $"current-delete-admin-{Guid.NewGuid():N}",
            "current-admin-password",
            "admin",
            []);
        var target = await authorityCommands.CreateAgentAsync(
            $"delete-target-{Guid.NewGuid():N}",
            "target-password");
        Assert.True(staleAdmin.IsSuccess, staleAdmin.Error?.Message);
        Assert.True(currentAdmin.IsSuccess, currentAdmin.Error?.Message);
        Assert.True(target.IsSuccess, target.Error?.Message);

        var demoted = 0;
        await using var staleCommandHost = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            configureServices: services => UserEventRepositoryTestDecorators.DecorateUserEventRepository(
                services,
                (_, inner) => new DelegatingUserEventRepository(
                    inner,
                    beforeSnapshot: async (_, _, cancellationToken) =>
                    {
                        if (Interlocked.Exchange(ref demoted, 1) == 0)
                        {
                            var update = await authorityCommands.UpdateUserAsync(
                                staleAdmin.Value.Id,
                                new UserUpdateRequest(Role: "agent"),
                                cancellationToken);
                            Assert.True(update.IsSuccess, update.Error?.Message);
                        }
                    })));

        var staleDelete = await staleCommandHost.Services.GetRequiredService<UserCommandService>()
            .DeleteUserAsync(target.Value.Id, staleAdmin.Value.Id, CancellationToken.None);

        Assert.True(staleDelete.IsFailure);
        Assert.Equal("user.delete.forbidden", staleDelete.Error.Code);
        Assert.True((await authorityHost.Services.GetRequiredService<IUserQueries>()
            .GetByIdAsync(target.Value.Id, CancellationToken.None)).IsSuccess);
        var currentDelete = await authorityCommands.DeleteUserAsync(
            target.Value.Id,
            currentAdmin.Value.Id,
            CancellationToken.None);
        Assert.True(currentDelete.IsSuccess, currentDelete.Error?.Message);
    }

    [Fact]
    public async Task StaleAdminCannotChangePasswordAfterDemotionButCurrentAdminCan()
    {
        await using var authorityHost = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var authorityCommands = authorityHost.Services.GetRequiredService<UserCommandService>();
        var staleAdmin = await authorityCommands.CreateUserAsync(
            $"stale-password-admin-{Guid.NewGuid():N}",
            "stale-admin-password",
            "admin",
            []);
        var currentAdmin = await authorityCommands.CreateUserAsync(
            $"current-password-admin-{Guid.NewGuid():N}",
            "current-admin-password",
            "admin",
            []);
        var target = await authorityCommands.CreateAgentAsync(
            $"password-target-{Guid.NewGuid():N}",
            "target-password");
        Assert.True(staleAdmin.IsSuccess, staleAdmin.Error?.Message);
        Assert.True(currentAdmin.IsSuccess, currentAdmin.Error?.Message);
        Assert.True(target.IsSuccess, target.Error?.Message);

        var demoted = 0;
        await using var staleCommandHost = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            configureServices: services => UserEventRepositoryTestDecorators.DecorateUserEventRepository(
                services,
                (_, inner) => new DelegatingUserEventRepository(
                    inner,
                    beforeSnapshot: async (_, _, cancellationToken) =>
                    {
                        if (Interlocked.Exchange(ref demoted, 1) == 0)
                        {
                            var update = await authorityCommands.UpdateUserAsync(
                                staleAdmin.Value.Id,
                                new UserUpdateRequest(Role: "agent"),
                                cancellationToken);
                            Assert.True(update.IsSuccess, update.Error?.Message);
                        }
                    })));

        var staleChange = await staleCommandHost.Services.GetRequiredService<UserCommandService>()
            .UpdatePasswordAsync(target.Value.Id, staleAdmin.Value.Id, null, "forbidden-password");

        Assert.True(staleChange.IsFailure);
        Assert.Equal("user.password.forbidden", staleChange.Error.Code);
        Assert.True((await authorityCommands.AuthenticateAsync(
            target.Value.Username,
            "target-password",
            CancellationToken.None)).IsSuccess);
        var currentChange = await authorityCommands.UpdatePasswordAsync(
            target.Value.Id,
            currentAdmin.Value.Id,
            null,
            "authorized-password",
            CancellationToken.None);
        Assert.True(currentChange.IsSuccess, currentChange.Error?.Message);
        Assert.True((await authorityCommands.AuthenticateAsync(
            target.Value.Username,
            "authorized-password",
            CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task DifferentUsernamesBothAppendAndDeletedUsernameCanBeReusedWithFreshIdentity()
    {
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var first = await commands.CreateUserAsync($"first-{Guid.NewGuid():N}", "password-one", "agent", ["chat"]);
        var secondName = $"reuse-{Guid.NewGuid():N}";
        var second = await commands.CreateUserAsync(secondName, "password-two", "agent", ["chat"]);
        var administrator = await commands.CreateUserAsync(
            $"delete-admin-{Guid.NewGuid():N}",
            "admin-password",
            "admin",
            []);
        Assert.True(first.IsSuccess, first.Error?.Message);
        Assert.True(second.IsSuccess, second.Error?.Message);
        Assert.True(administrator.IsSuccess, administrator.Error?.Message);

        var deleted = await commands.DeleteUserAsync(second.Value.Id, administrator.Value.Id, CancellationToken.None);
        Assert.True(deleted.IsSuccess, deleted.Error?.Message);
        var recreated = await commands.CreateUserAsync(secondName, "password-three", "agent", ["chat"]);

        Assert.True(recreated.IsSuccess, recreated.Error?.Message);
        Assert.NotEqual(second.Value.Id, recreated.Value.Id);
    }

    [Fact]
    public async Task UnknownUsernameAndWrongPasswordHaveIdenticalInvalidCredentialResults()
    {
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var username = $"auth-{Guid.NewGuid():N}";
        var created = await commands.CreateUserAsync(username, "correct-password", "agent", ["chat"]);
        Assert.True(created.IsSuccess, created.Error?.Message);

        var unknown = await commands.AuthenticateAsync($"unknown-{Guid.NewGuid():N}", "anything", CancellationToken.None);
        var wrongPassword = await commands.AuthenticateAsync(username, "wrong-password", CancellationToken.None);

        Assert.True(unknown.IsFailure);
        Assert.True(wrongPassword.IsFailure);
        Assert.Equal(unknown.Error.Code, wrongPassword.Error.Code);
        Assert.Equal(unknown.Error.Message, wrongPassword.Error.Message);
    }

    [Fact]
    public async Task AgentCreationDefaultsPermissionsAndProfilePatchPreservesUnchangedFields()
    {
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var username = $"agent-{Guid.NewGuid():N}";
        var created = await commands.CreateAgentAsync(username, "agent-password");

        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.Equal("agent", created.Value.Role);
        Assert.Equal(["chat"], created.Value.Permissions);
        Assert.True(created.Value.ReceiveAiConversations);

        var updated = await commands.UpdateUserAsync(
            created.Value.Id,
            new UserUpdateRequest(
                Nickname: "  Alice Agent ",
                Email: "  alice@example.test ",
                ReceiveAiConversations: false));

        Assert.True(updated.IsSuccess, updated.Error?.Message);
        Assert.Equal("Alice Agent", updated.Value.Nickname);
        Assert.Equal("alice@example.test", updated.Value.Email);
        Assert.False(updated.Value.ReceiveAiConversations);
        Assert.Equal("agent", updated.Value.Role);
        Assert.Equal(["chat"], updated.Value.Permissions);

        var profile = await commands.UpdateProfileAsync(
            created.Value.Id,
            new UserProfileUpdateRequest(Email: "next@example.test"));
        Assert.True(profile.IsSuccess, profile.Error?.Message);
        Assert.Equal("Alice Agent", profile.Value.Nickname);
        Assert.Equal("next@example.test", profile.Value.Email);
        Assert.Equal(["chat"], profile.Value.Permissions);

        var resetPermissions = await commands.UpdateUserAsync(
            created.Value.Id,
            new UserUpdateRequest(Permissions: []));
        Assert.True(resetPermissions.IsSuccess, resetPermissions.Error?.Message);
        Assert.Equal(["chat"], resetPermissions.Value.Permissions);
    }

    [Fact]
    public async Task PasswordUpdatesEnforceSelfVerificationAndAdministratorRestrictions()
    {
        await using var host = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var commands = host.Services.GetRequiredService<UserCommandService>();
        var queries = host.Services.GetRequiredService<IUserQueries>();
        var agent = await commands.CreateAgentAsync($"password-agent-{Guid.NewGuid():N}", "initial-password");
        var administrator = await commands.CreateUserAsync(
            $"password-admin-{Guid.NewGuid():N}",
            "administrator-password",
            "admin",
            []);
        var secondAdministrator = await commands.CreateUserAsync(
            $"password-admin-target-{Guid.NewGuid():N}",
            "second-admin-password",
            "admin",
            []);
        Assert.True(agent.IsSuccess, agent.Error?.Message);
        Assert.True(administrator.IsSuccess, administrator.Error?.Message);
        Assert.True(secondAdministrator.IsSuccess, secondAdministrator.Error?.Message);

        Assert.True((await commands.UpdatePasswordAsync(
            agent.Value.Id,
            agent.Value.Id,
            null,
            "next-password")).IsFailure);
        Assert.True((await commands.UpdatePasswordAsync(
            agent.Value.Id,
            agent.Value.Id,
            "wrong-old-password",
            "next-password")).IsFailure);

        var administratorChange = await commands.UpdatePasswordAsync(
            agent.Value.Id,
            administrator.Value.Id,
            null,
            "administrator-set-password");
        Assert.True(administratorChange.IsSuccess, administratorChange.Error?.Message);
        var credentials = await queries.FindCredentialsByUsernameAsync(
            agent.Value.Username,
            CancellationToken.None);
        Assert.True(credentials.IsSuccess, credentials.Error?.Message);
        Assert.True(UserCommandService.VerifyPassword(
            "administrator-set-password",
            credentials.Value.PasswordHash));

        var selfChange = await commands.UpdatePasswordAsync(
            agent.Value.Id,
            agent.Value.Id,
            "administrator-set-password",
            "self-set-password");
        Assert.True(selfChange.IsSuccess, selfChange.Error?.Message);
        Assert.True((await commands.AuthenticateAsync(agent.Value.Username, "administrator-set-password")).IsFailure);
        Assert.True((await commands.AuthenticateAsync(agent.Value.Username, "self-set-password")).IsSuccess);

        Assert.True((await commands.UpdatePasswordAsync(
            secondAdministrator.Value.Id,
            administrator.Value.Id,
            null,
            "not-allowed")).IsFailure);
        Assert.True((await commands.UpdatePasswordAsync(
            administrator.Value.Id,
            administrator.Value.Id,
            "administrator-password",
            "not-allowed")).IsFailure);
    }

    private static async Task<long> ReadStoredAggregateVersionAsync(string connectionString, long userId)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT aggregate_version FROM users WHERE id = @id",
            connection);
        command.Parameters.AddWithValue("id", userId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadStoredPermissionsAsync(string connectionString, long userId)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT permissions::text FROM users WHERE id = @id",
            connection);
        command.Parameters.AddWithValue("id", userId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> CountUserRowsAsync(string connectionString, long userId)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM users WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", userId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> CountUserKeysAsync(string connectionString, long userId)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM aggregate_data_keys
            WHERE aggregate_type = 'user' AND aggregate_id = @id
            """,
            connection);
        command.Parameters.AddWithValue("id", userId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
