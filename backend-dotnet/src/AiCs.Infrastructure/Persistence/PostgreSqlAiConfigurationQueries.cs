using System.Globalization;
using AiCs.Application.AiConfigurations;
using AiCs.Domain.AiConfigurations;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlAiConfigurationQueries(
    NpgsqlDataSource dataSource,
    IEventStore eventStore,
    ProjectionBarrier projectionBarrier) : IAiConfigurationQueries
{
    public async Task<Result<AiConfigurationView?>> FindByIdAsync(
        long id,
        CancellationToken cancellationToken)
    {
        if (id <= 0)
        {
            return Result.Success<AiConfigurationView?>(null);
        }

        var barrier = await WaitForCurrentProjectionAsync(id, cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<AiConfigurationView?>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, user_id, provider, api_url, model, model_type, is_active, is_public,
                    description, created_at, updated_at
                FROM ai_configurations
                WHERE id = @id
                """,
                connection);
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? Result.Success<AiConfigurationView?>(ReadView(reader))
                : Result.Success<AiConfigurationView?>(null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<AiConfigurationView?>();
        }
    }

    public async Task<Result<AiConfigurationView?>> FindAsync(
        long userId,
        long id,
        CancellationToken cancellationToken)
    {
        if (userId <= 0 || id <= 0)
        {
            return Result.Success<AiConfigurationView?>(null);
        }

        var barrier = await WaitForCurrentProjectionAsync(id, cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<AiConfigurationView?>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, user_id, provider, api_url, model, model_type, is_active, is_public,
                    description, created_at, updated_at
                FROM ai_configurations
                WHERE user_id = @userId AND id = @id
                """,
                connection);
            command.Parameters.AddWithValue("userId", userId);
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? Result.Success<AiConfigurationView?>(ReadView(reader))
                : Result.Success<AiConfigurationView?>(null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<AiConfigurationView?>();
        }
    }

    public async Task<Result<IReadOnlyList<AiConfigurationView>>> ListAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        if (userId < 0)
        {
            return Result.Failure<IReadOnlyList<AiConfigurationView>>(Error.Validation(
                "ai_configuration.query.user_invalid",
                "A non-negative user ID is required."));
        }

        var barrier = await WaitForAllConfigurationProjectionsAsync(cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<IReadOnlyList<AiConfigurationView>>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, user_id, provider, api_url, model, model_type, is_active, is_public,
                    description, created_at, updated_at
                FROM ai_configurations
                WHERE user_id = @userId
                ORDER BY id
                """,
                connection);
            command.Parameters.AddWithValue("userId", userId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var configurations = new List<AiConfigurationView>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                configurations.Add(ReadView(reader));
            }

            return Result.Success<IReadOnlyList<AiConfigurationView>>(configurations);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<IReadOnlyList<AiConfigurationView>>();
        }
    }

    public async Task<Result<IReadOnlyList<AiConfigurationView>>> ListPublicAsync(
        string modelType,
        CancellationToken cancellationToken)
    {
        var barrier = await WaitForAllConfigurationProjectionsAsync(cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<IReadOnlyList<AiConfigurationView>>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, user_id, provider, api_url, model, model_type, is_active, is_public,
                    description, created_at, updated_at
                FROM ai_configurations
                WHERE is_active = TRUE AND is_public = TRUE
                    AND (@modelType = '' OR model_type = @modelType)
                ORDER BY provider, model
                """,
                connection);
            command.Parameters.AddWithValue("modelType", modelType ?? string.Empty);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var configurations = new List<AiConfigurationView>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                configurations.Add(ReadView(reader));
            }

            return Result.Success<IReadOnlyList<AiConfigurationView>>(configurations);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<IReadOnlyList<AiConfigurationView>>();
        }
    }

    private async Task<Result> WaitForCurrentProjectionAsync(long id, CancellationToken cancellationToken)
    {
        var version = await eventStore.GetVersionAsync(AiConfigurationAggregate.StreamId(id), cancellationToken)
            .ConfigureAwait(false);
        return version.IsFailure
            ? Result.Failure(version.Error)
            : await projectionBarrier.WaitAsync(
                    AiConfigurationAggregate.StreamId(id),
                    version.Value,
                    cancellationToken)
                .ConfigureAwait(false);
    }

    private async Task<Result> WaitForAllConfigurationProjectionsAsync(CancellationToken cancellationToken)
    {
        string[] streamIds;
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT DISTINCT stream_id
                FROM event_store
                WHERE stream_id LIKE 'ai-configuration:%'
                ORDER BY stream_id
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var streams = new List<string>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                streams.Add(reader.GetString(0));
            }

            streamIds = streams.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed();
        }

        foreach (var streamId in streamIds)
        {
            var version = await eventStore.GetVersionAsync(streamId, cancellationToken).ConfigureAwait(false);
            if (version.IsFailure)
            {
                return Result.Failure(version.Error);
            }

            var barrier = await projectionBarrier.WaitAsync(streamId, version.Value, cancellationToken)
                .ConfigureAwait(false);
            if (barrier.IsFailure)
            {
                return barrier;
            }
        }

        return Result.Success();
    }

    private static AiConfigurationView ReadView(NpgsqlDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            string.Empty,
            reader.GetBoolean(6),
            reader.GetBoolean(7),
            reader.GetString(8),
            FormatTimestamp(reader.GetFieldValue<DateTimeOffset>(9)),
            FormatTimestamp(reader.GetFieldValue<DateTimeOffset>(10)));

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static Result<T> QueryFailed<T>() =>
        Result.Failure<T>(Error.Failure(
            "ai_configuration.query.failed",
            "AI configuration data could not be queried."));

    private static Result QueryFailed() =>
        Result.Failure(Error.Failure(
            "ai_configuration.query.failed",
            "AI configuration data could not be queried."));
}
