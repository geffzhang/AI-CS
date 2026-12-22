using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class UsernameCollationIntegrationTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task UsernameCollationIgnoresCaseAndAccentsAndEnforcesUniqueness()
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddAiCsInfrastructure(fixture.ConnectionString)
            .BuildServiceProvider();
        await services.GetRequiredService<DatabaseInitializer>().InitializeAsync();

        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            CREATE TEMP TABLE username_collation_test (
                username text COLLATE app_username_ci UNIQUE
            );
            INSERT INTO username_collation_test(username) VALUES ('café');
            SELECT 'CAFÉ' COLLATE app_username_ci = 'cafe' COLLATE app_username_ci;
            """,
            connection);

        Assert.True((bool)(await command.ExecuteScalarAsync())!);

        await using var duplicate = new NpgsqlCommand(
            "INSERT INTO username_collation_test(username) VALUES ('CAFE')",
            connection);
        var exception = await Assert.ThrowsAsync<PostgresException>(() => duplicate.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, exception.SqlState);
    }
}
