using Compendium.Adapters.PostgreSQL.EventStore;
using Microsoft.Extensions.Logging;

namespace AiCs.Infrastructure.Persistence;

public sealed class DatabaseInitializer(
    PostgreSqlEventStore eventStore,
    SqlMigrationRunner migrationRunner,
    ILogger<DatabaseInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Compendium.Core.Results.Result result;
        try
        {
            result = await eventStore.InitializeSchemaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Compendium PostgreSQL schema initialization failed.");
            throw;
        }

        if (result.IsFailure)
        {
            logger.LogError(
                "Compendium PostgreSQL schema initialization failed: {ErrorCode} {ErrorMessage}",
                result.Error.Code,
                result.Error.Message);
            throw new InvalidOperationException(
                $"Compendium PostgreSQL schema initialization failed: {result.Error.Message}");
        }

        await migrationRunner.ApplyAsync(cancellationToken).ConfigureAwait(false);
    }
}
