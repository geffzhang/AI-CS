using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class SqlMigrationRunner(
    NpgsqlDataSource dataSource,
    ILogger<SqlMigrationRunner> logger)
{
    private const long MigrationLockKey = 0x414943534D494752;

    private const string MigrationTableSql = """
        CREATE TABLE IF NOT EXISTS app_schema_migrations (
            version text PRIMARY KEY,
            applied_at timestamptz NOT NULL
        );
        """;

    private readonly Assembly _assembly = typeof(SqlMigrationRunner).Assembly;
    private readonly string _resourcePrefix = $"{typeof(SqlMigrationRunner).Namespace}.Migrations.";

    public async Task ApplyAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await AcquireMigrationLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(MigrationTableSql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var migrations = _assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(_resourcePrefix, StringComparison.Ordinal)
                && name.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (migrations.Length == 0)
        {
            throw new InvalidOperationException("No embedded SQL migrations were found.");
        }

        foreach (var resourceName in migrations)
        {
            await ApplyMigrationAsync(connection, resourceName, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ApplyMigrationAsync(
        NpgsqlConnection connection,
        string resourceName,
        CancellationToken cancellationToken)
    {
        var version = resourceName[_resourcePrefix.Length..^".sql".Length];
        var resource = _assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration {resourceName} could not be opened.");
        using var reader = new StreamReader(resource, Encoding.UTF8);
        var sql = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new InvalidOperationException($"Embedded migration {version} is empty.");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AcquireMigrationLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

            await using (var appliedCommand = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM app_schema_migrations WHERE version = @version)",
                connection,
                transaction))
            {
                appliedCommand.Parameters.AddWithValue("version", version);
                var alreadyApplied = (bool)(await appliedCommand.ExecuteScalarAsync(cancellationToken)
                    .ConfigureAwait(false))!;
                if (alreadyApplied)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            await using (var migrationCommand = new NpgsqlCommand(sql, connection, transaction))
            {
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var recordCommand = new NpgsqlCommand(
                "INSERT INTO app_schema_migrations(version, applied_at) VALUES (@version, now())",
                connection,
                transaction))
            {
                recordCommand.Parameters.AddWithValue("version", version);
                await recordCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Applied database migration {MigrationVersion}", version);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Database migration {MigrationVersion} failed", version);
            throw;
        }
    }

    private static async Task AcquireMigrationLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(@lockKey)",
            connection,
            transaction);
        command.Parameters.AddWithValue("lockKey", MigrationLockKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
