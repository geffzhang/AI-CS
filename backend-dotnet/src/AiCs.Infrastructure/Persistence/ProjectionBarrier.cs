using Compendium.Core.Results;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class ProjectionBarrier(
    NpgsqlDataSource dataSource,
    IEnumerable<IOrderedProjection> projections,
    ILogger<ProjectionBarrier> logger)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private readonly IOrderedProjection[] _projections = projections.ToArray();

    public async Task<Result> WaitAsync(
        string streamId,
        long version,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(streamId) || version < 0)
        {
            return Result.Failure(Error.Validation(
                "projection.barrier.invalid_target",
                "A stream ID and non-negative version are required."));
        }

        if (version == 0)
        {
            return Result.Success();
        }

        var projectionNames = _projections
            .Where(projection => projection.HandlesStream(streamId))
            .Select(projection => projection.Name)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (projectionNames.Length == 0)
        {
            return Result.Failure(Error.Failure(
                "projection.barrier.no_projections",
                "The event append succeeded, but no projection is configured to confirm it."));
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var command = new NpgsqlCommand(
                    """
                    SELECT count(*)
                    FROM projection_cursors
                    WHERE projection_name = ANY(@projectionNames)
                        AND stream_id = @streamId
                        AND stream_version >= @version
                    """,
                    connection);
                command.Parameters.AddWithValue("projectionNames", projectionNames);
                command.Parameters.AddWithValue("streamId", streamId);
                command.Parameters.AddWithValue("version", version);

                var confirmedCount = (long)(await command.ExecuteScalarAsync(cancellationToken)
                    .ConfigureAwait(false))!;
                if (confirmedCount == projectionNames.Length)
                {
                    return Result.Success();
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return NotConfirmed(streamId, version, "waiting was cancelled or timed out");
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Projection barrier could not confirm stream {StreamId} version {Version}",
                streamId,
                version);
            return Result.Failure(Error.Failure(
                "projection.barrier.unconfirmed",
                $"The event append succeeded, but projection progress for stream '{streamId}' " +
                $"version {version} could not be confirmed."));
        }
    }

    private static Result NotConfirmed(string streamId, long version, string reason) =>
        Result.Failure(Error.Failure(
            "projection.barrier.unconfirmed",
            $"The event was already appended successfully, but projection progress for stream '{streamId}' " +
            $"version {version} " +
            $"was not confirmed because {reason}."));
}
