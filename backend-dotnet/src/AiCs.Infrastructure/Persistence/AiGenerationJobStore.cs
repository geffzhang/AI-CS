using AiCs.Application.AiChat;
using Compendium.Core.Results;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class AiGenerationJobStore(
    NpgsqlDataSource dataSource,
    ILogger<AiGenerationJobStore> logger) : IAiGenerationJobStore
{
    public async Task<Result<AiGenerationJob?>> ClaimNextAsync(
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (leaseDuration <= TimeSpan.Zero)
        {
            return Result.Failure<AiGenerationJob?>(Error.Validation(
                "ai_generation_job.lease_duration_invalid",
                "A positive lease duration is required."));
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                WITH candidate AS (
                    SELECT source_message_id
                    FROM ai_generation_jobs
                    WHERE status='pending'
                        OR (status='leased' AND lease_expires_at <= now())
                    ORDER BY created_at, source_message_id
                    FOR UPDATE SKIP LOCKED
                    LIMIT 1
                )
                UPDATE ai_generation_jobs AS job
                SET status='leased',
                    attempt_count=job.attempt_count+1,
                    lease_expires_at=now()+@leaseDuration,
                    updated_at=now()
                FROM candidate
                WHERE job.source_message_id=candidate.source_message_id
                RETURNING job.source_message_id, job.conversation_id, job.ai_configuration_id,
                    job.attempt_count, job.lease_expires_at
                """,
                connection);
            command.Parameters.AddWithValue("leaseDuration", leaseDuration);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Result.Success<AiGenerationJob?>(null);
            }

            var job = new AiGenerationJob(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt32(3),
                reader.GetFieldValue<DateTimeOffset>(4));
            return Result.Success<AiGenerationJob?>(job);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NpgsqlException exception)
        {
            logger.LogError(exception, "Could not claim an AI generation job.");
            return Result.Failure<AiGenerationJob?>(Error.Failure(
                "ai_generation_job.claim_failed",
                "A generation job could not be claimed."));
        }
    }
}
