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
        await using var first = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        await using var second = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var firstCommand = first.Services.GetRequiredService<UserCommandService>();
        var secondCommand = second.Services.GetRequiredService<UserCommandService>();
        var firstEventStore = first.Services.GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>();
        var versionBefore = await firstEventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
        Assert.True(versionBefore.IsSuccess, versionBefore.Error?.Message);

        var results = await Task.WhenAll(
            firstCommand.CreateUserAsync(firstUsername, "password-one", "agent", ["chat"]),
            secondCommand.CreateUserAsync(secondUsername, "password-two", "agent", ["chat"]));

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
}
