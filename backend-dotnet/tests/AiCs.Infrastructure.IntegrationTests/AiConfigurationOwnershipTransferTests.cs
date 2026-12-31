using AiCs.Application.AiConfigurations;
using AiCs.Application.Users;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class AiConfigurationOwnershipTransferTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task DeletingUserTransfersConfigurationToAdministrator()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var users = services.GetRequiredService<UserCommandService>();
        var admin = await users.CreateUserAsync(
            "config-admin-" + Guid.NewGuid().ToString("N"),
            "test-password",
            "admin",
            []);
        var owner = await users.CreateAgentAsync(
            "config-owner-" + Guid.NewGuid().ToString("N"),
            "test-password");
        Assert.True(admin.IsSuccess, admin.Error?.Message);
        Assert.True(owner.IsSuccess, owner.Error?.Message);

        var config = await services.GetRequiredService<AiConfigurationCommandService>().CreateAsync(
            owner.Value.Id,
            owner.Value.Id,
            new AiConfigurationWrite(
                "openai",
                "https://api.example.test/v1/chat/completions",
                "test-secret-owner",
                "model-a",
                "text",
                true,
                false,
                "fixture"),
            CancellationToken.None);
        Assert.True(config.IsSuccess, config.Error?.Message);

        var deleted = await users.DeleteUserAsync(
            owner.Value.Id,
            admin.Value.Id,
            CancellationToken.None);

        Assert.True(deleted.IsSuccess, deleted.Error?.Message);
        Assert.Equal(1, deleted.Value);
        var transferred = await services.GetRequiredService<IAiConfigurationQueries>()
            .ListAsync(admin.Value.Id, CancellationToken.None);
        Assert.True(transferred.IsSuccess, transferred.Error?.Message);
        Assert.Contains(transferred.Value, item => item.Id == config.Value.Id);

        var repeatedTransfer = await services.GetRequiredService<IAgentConfigurationOwnershipTransfer>()
            .TransferAsync(owner.Value.Id, admin.Value.Id, CancellationToken.None);
        Assert.True(repeatedTransfer.IsSuccess, repeatedTransfer.Error?.Message);
        Assert.Equal(0, repeatedTransfer.Value);
    }
}
