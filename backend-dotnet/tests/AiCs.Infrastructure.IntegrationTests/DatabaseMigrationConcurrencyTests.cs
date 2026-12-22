using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class DatabaseMigrationConcurrencyTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task ConcurrentRunnersApplyMigrationOnce()
    {
        var schema = $"migration_concurrency_{Guid.NewGuid():N}";
        await using (var adminDataSource = NpgsqlDataSource.Create(fixture.ConnectionString))
        await using (var connection = await adminDataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            var connectionStringBuilder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = schema,
            };
            var schemaConnectionString = connectionStringBuilder.ConnectionString;
            await using var firstServices = CreateServices(schemaConnectionString);
            await using var secondServices = CreateServices(schemaConnectionString);
            var firstRunner = firstServices.GetRequiredService<SqlMigrationRunner>();
            var secondRunner = secondServices.GetRequiredService<SqlMigrationRunner>();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var firstApply = ApplyWhenReleasedAsync(firstRunner, start.Task);
            var secondApply = ApplyWhenReleasedAsync(secondRunner, start.Task);
            start.SetResult();
            await Task.WhenAll(firstApply, secondApply);

            await using var dataSource = NpgsqlDataSource.Create(schemaConnectionString);
            await using var verificationConnection = await dataSource.OpenConnectionAsync();
            await using var countCommand = new NpgsqlCommand(
                "SELECT count(*) FROM app_schema_migrations WHERE version = '0001_identity_foundation'",
                verificationConnection);

            Assert.Equal(1L, (long)(await countCommand.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var adminDataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
            await using var connection = await adminDataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static ServiceProvider CreateServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAiCsInfrastructure(connectionString);
        return services.BuildServiceProvider();
    }

    private static async Task ApplyWhenReleasedAsync(SqlMigrationRunner runner, Task start)
    {
        await start;
        await runner.ApplyAsync();
    }
}
