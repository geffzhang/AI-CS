using Npgsql;
using Testcontainers.PostgreSql;

namespace AiCs.Infrastructure.IntegrationTests;

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private const string SyntheticEncryptionKey = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17.4")
        .WithDatabase("aics_test")
        .WithUsername("aics_test")
        .WithPassword("local-test-password")
        .Build();
    private string? _previousEncryptionKey;

    public string ConnectionString => _container.GetConnectionString();

    public async Task<string> CreateIsolatedDatabaseAsync()
    {
        // The collection container owns these databases and removes them at teardown.
        var database = $"test_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(ConnectionString);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
        await create.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(ConnectionString) { Database = database }.ConnectionString;
    }

    public async Task InitializeAsync()
    {
        _previousEncryptionKey = Environment.GetEnvironmentVariable("ENCRYPTION_KEY");
        Environment.SetEnvironmentVariable("ENCRYPTION_KEY", SyntheticEncryptionKey);
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
        Environment.SetEnvironmentVariable("ENCRYPTION_KEY", _previousEncryptionKey);
    }
}
