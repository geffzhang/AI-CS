using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiCs.Application.Users;
using AiCs.Api.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class BootstrapAdminTests(PostgreSqlApiFixture fixture)
{
    [Fact]
    public async Task NoPasswordSkipsDefaultAdministratorCreation()
    {
        await using var factory = fixture.CreateFactory(adminUsername: "", adminPassword: "");
        var credentials = await factory.Services.GetRequiredService<IUserQueries>()
            .FindCredentialsByUsernameAsync("admin", CancellationToken.None);

        Assert.True(credentials.IsFailure);
        Assert.Equal("user.not_found", credentials.Error.Code);
    }

    [Fact]
    public async Task ConfiguredPasswordCreatesCostTenAdminAndIsIdempotentAcrossRestarts()
    {
        const string initialPassword = "bootstrap-initial-password";
        const string replacementPassword = "bootstrap-replacement-password";
        UserCredential created;
        await using (var factory = fixture.CreateFactory(adminUsername: "", adminPassword: initialPassword))
        {
            var queries = factory.Services.GetRequiredService<IUserQueries>();
            var bootstrapper = factory.Services.GetRequiredService<DefaultAdminBootstrapper>();
            var credentials = await queries.FindCredentialsByUsernameAsync("admin", CancellationToken.None);
            Assert.True(credentials.IsSuccess, credentials.Error?.Message);
            created = credentials.Value;
            Assert.Equal("admin", created.Role);
            Assert.StartsWith("$2a$10$", created.PasswordHash, StringComparison.Ordinal);
            Assert.True(UserCommandService.VerifyPassword(initialPassword, created.PasswordHash));

            await bootstrapper.InitializeAsync();
            var afterSecondInitialization = await queries.FindCredentialsByUsernameAsync(
                "admin",
                CancellationToken.None);
            Assert.True(afterSecondInitialization.IsSuccess, afterSecondInitialization.Error?.Message);
            Assert.Equal(created.PasswordHash, afterSecondInitialization.Value.PasswordHash);
        }

        await using var restarted = fixture.CreateFactory(adminUsername: "", adminPassword: replacementPassword);
        using var client = restarted.CreateClient();
        using var originalLogin = await client.PostAsJsonAsync(
            "/login",
            new { username = "admin", password = initialPassword });
        Assert.Equal(HttpStatusCode.OK, originalLogin.StatusCode);
        using var replacementLogin = await client.PostAsJsonAsync(
            "/login",
            new { username = "admin", password = replacementPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, replacementLogin.StatusCode);
    }

    [Fact]
    public async Task ExistingUsernameIsNotPromotedOrReset()
    {
        const string existingPassword = "existing-agent-password";
        const string bootstrapPassword = "must-not-replace-password";
        await using (var factory = fixture.CreateFactory())
        {
            var created = await factory.Services.GetRequiredService<UserCommandService>()
                .CreateAgentAsync("admin", existingPassword);
            Assert.True(created.IsSuccess, created.Error?.Message);
        }

        await using var restarted = fixture.CreateFactory(adminUsername: "", adminPassword: bootstrapPassword);
        using var client = restarted.CreateClient();
        var credentials = await restarted.Services.GetRequiredService<IUserQueries>()
            .FindCredentialsByUsernameAsync("admin", CancellationToken.None);
        Assert.True(credentials.IsSuccess, credentials.Error?.Message);
        Assert.Equal("agent", credentials.Value.Role);

        using var existingLogin = await client.PostAsJsonAsync(
            "/login",
            new { username = "admin", password = existingPassword });
        Assert.Equal(HttpStatusCode.OK, existingLogin.StatusCode);
        using var bootstrapLogin = await client.PostAsJsonAsync(
            "/login",
            new { username = "admin", password = bootstrapPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, bootstrapLogin.StatusCode);
    }

    [Fact]
    public void AdminUsernameDefaultsToAdmin()
    {
        var options = BootstrapAdminOptions.FromConfiguration(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>())
                .Build());

        Assert.Equal("admin", options.Username);
        Assert.Null(options.Password);
    }
}
