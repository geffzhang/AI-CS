using AiCs.Application.Health;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace AiCs.Api.ContractTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgreSqlApiCollection : ICollectionFixture<PostgreSqlApiFixture>
{
    public const string Name = "PostgreSQL API contract tests";
}

public sealed class PostgreSqlApiFixture : IAsyncLifetime
{
    private const string SyntheticEncryptionKey = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17.4")
        .WithDatabase("aics_api_test")
        .WithUsername("aics_api_test")
        .WithPassword("local-test-password")
        .Build();
    private string? _previousEncryptionKey;

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        _previousEncryptionKey = Environment.GetEnvironmentVariable("ENCRYPTION_KEY");
        Environment.SetEnvironmentVariable("ENCRYPTION_KEY", SyntheticEncryptionKey);
        await _container.StartAsync();
    }

    public ApiTestFactory CreateFactory(
        string adminUsername = "admin",
        string? adminPassword = "",
        IRetrievalHealth? retrievalHealth = null) =>
        new(ConnectionString, adminUsername, adminPassword, retrievalHealth);

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
        Environment.SetEnvironmentVariable("ENCRYPTION_KEY", _previousEncryptionKey);
    }
}

public sealed class ApiTestFactory(
    string connectionString,
    string adminUsername,
    string? adminPassword,
    IRetrievalHealth? retrievalHealth) : WebApplicationFactory<global::Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["ADMIN_USERNAME"] = adminUsername,
                ["ADMIN_PASSWORD"] = adminPassword
            }));
        if (retrievalHealth is not null)
        {
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IRetrievalHealth>(retrievalHealth));
        }
    }
}
