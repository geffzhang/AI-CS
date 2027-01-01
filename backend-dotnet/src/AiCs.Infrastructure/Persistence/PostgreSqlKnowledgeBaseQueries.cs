using AiCs.Application.KnowledgeBases;
using AiCs.Domain.KnowledgeBases;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlKnowledgeBaseQueries(
    NpgsqlDataSource dataSource,
    IEventStore eventStore,
    ProjectionBarrier projectionBarrier) : IKnowledgeBaseQueries
{
    public async Task<Result<KnowledgeBaseSummary?>> FindByIdAsync(
        long id,
        CancellationToken cancellationToken)
    {
        if (id <= 0)
        {
            return Result.Success<KnowledgeBaseSummary?>(null);
        }

        var barrier = await WaitForCurrentProjectionAsync(id, cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary?>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, name, description, document_count, rag_enabled, created_at, updated_at
                FROM knowledge_bases
                WHERE id = @id
                """,
                connection);
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? Result.Success<KnowledgeBaseSummary?>(ReadSummary(reader))
                : Result.Success<KnowledgeBaseSummary?>(null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<KnowledgeBaseSummary?>();
        }
    }

    public async Task<Result<IReadOnlyList<KnowledgeBaseSummary>>> ListAsync(
        CancellationToken cancellationToken)
    {
        var barrier = await WaitForAllKnowledgeBaseProjectionsAsync(cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<IReadOnlyList<KnowledgeBaseSummary>>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, name, description, document_count, rag_enabled, created_at, updated_at
                FROM knowledge_bases
                ORDER BY created_at DESC
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var knowledgeBases = new List<KnowledgeBaseSummary>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                knowledgeBases.Add(ReadSummary(reader));
            }

            return Result.Success<IReadOnlyList<KnowledgeBaseSummary>>(knowledgeBases);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<IReadOnlyList<KnowledgeBaseSummary>>();
        }
    }

    private async Task<Result> WaitForCurrentProjectionAsync(
        long id,
        CancellationToken cancellationToken)
    {
        var streamId = KnowledgeBaseAggregate.StreamId(id);
        var version = await eventStore.GetVersionAsync(streamId, cancellationToken).ConfigureAwait(false);
        return version.IsFailure
            ? Result.Failure(version.Error)
            : await projectionBarrier.WaitAsync(streamId, version.Value, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result> WaitForAllKnowledgeBaseProjectionsAsync(
        CancellationToken cancellationToken)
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
                WHERE stream_id LIKE 'knowledge-base:%'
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

    private static KnowledgeBaseSummary ReadSummary(NpgsqlDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetBoolean(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.GetFieldValue<DateTimeOffset>(6));

    private static Result<T> QueryFailed<T>() =>
        Result.Failure<T>(Error.Failure(
            "knowledge_base.query.failed",
            "Knowledge base data could not be queried."));

    private static Result QueryFailed() =>
        Result.Failure(Error.Failure(
            "knowledge_base.query.failed",
            "Knowledge base data could not be queried."));
}
