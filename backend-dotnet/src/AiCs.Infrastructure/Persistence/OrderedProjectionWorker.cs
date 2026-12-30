using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public interface IOrderedProjection
{
    string Name { get; }

    bool HandlesStream(string streamId);

    Task ApplyAsync(
        IDomainEvent domainEvent,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken);
}

public interface IRebuildableOrderedProjection : IOrderedProjection
{
    bool RequiresTombstoneAwareRebuild(IReadOnlyList<IDomainEvent> events);

    Task ResetAsync(
        IReadOnlyList<IDomainEvent> events,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken);

    void CompleteRebuild();
}

public enum ProjectionWriteStage
{
    BeforeProjectionApply,
    UserRowDeleted,
    UserDataKeyDestroyed,
    ProjectionApplied,
    ReceiptWritten,
    CursorAdvanced,
    TransactionCommitted
}

public interface IProjectionWriteInterceptor
{
    Task AfterWriteAsync(
        ProjectionWriteStage stage,
        string projectionName,
        string streamId,
        long streamVersion,
        CancellationToken cancellationToken);
}

public sealed class OrderedProjectionWorker(
    IEventStore eventStore,
    NpgsqlDataSource dataSource,
    IEnumerable<IOrderedProjection> projections,
    IProjectionWriteInterceptor writeInterceptor,
    ILogger<OrderedProjectionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private readonly IOrderedProjection[] _projections = ValidateProjections(projections);

    public async Task ProcessStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);

        foreach (var projection in _projections.Where(p => p.HandlesStream(streamId)))
        {
            await ProcessProjectionAsync(projection, streamId, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RebuildStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);

        var owners = _projections.Where(p => p.HandlesStream(streamId)).ToArray();
        var rebuildable = owners.OfType<IRebuildableOrderedProjection>().ToArray();
        if (owners.Length > 0 && rebuildable.Length == 0)
        {
            throw new InvalidOperationException("No ordered projection supports replay rebuilding.");
        }

        await RebuildProjectionsAsync(rebuildable, streamId, cancellationToken).ConfigureAwait(false);
    }

    private async Task RebuildProjectionsAsync(
        IEnumerable<IRebuildableOrderedProjection> rebuildable,
        string streamId,
        CancellationToken cancellationToken)
    {
        foreach (var projection in rebuildable)
        {
            var cursorVersion = await GetCursorVersionAsync(
                    projection.Name,
                    streamId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (cursorVersion > 0)
            {
                await ProcessProjectionAsync(projection, streamId, cancellationToken).ConfigureAwait(false);
            }

            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await using (var lockEventStore = new NpgsqlCommand(
                    "LOCK TABLE event_store IN SHARE MODE",
                    connection,
                    transaction))
                {
                    await lockEventStore.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var versionResult = await eventStore.GetVersionAsync(streamId, cancellationToken)
                    .ConfigureAwait(false);
                if (versionResult.IsFailure)
                {
                    throw new InvalidOperationException(
                        $"Could not read event stream '{streamId}' version for rebuild: " +
                        versionResult.Error.Message);
                }

                var events = Array.Empty<IDomainEvent>();
                if (versionResult.Value > 0)
                {
                    var eventsResult = await eventStore.GetEventsInRangeAsync(
                            streamId,
                            1,
                            versionResult.Value,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (eventsResult.IsFailure)
                    {
                        throw new InvalidOperationException(
                            $"Could not read event stream '{streamId}' for rebuild: " +
                            eventsResult.Error.Message);
                    }

                    events = eventsResult.Value.ToArray();
                }

                await using (var ensureCursor = new NpgsqlCommand(
                    """
                    INSERT INTO projection_cursors(projection_name, stream_id, stream_version)
                    VALUES (@projectionName, @streamId, 0)
                    ON CONFLICT (projection_name, stream_id) DO NOTHING
                    """,
                    connection,
                    transaction))
                {
                    ensureCursor.Parameters.AddWithValue("projectionName", projection.Name);
                    ensureCursor.Parameters.AddWithValue("streamId", streamId);
                    await ensureCursor.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var lockCursor = new NpgsqlCommand(
                    """
                    SELECT stream_version
                    FROM projection_cursors
                    WHERE projection_name = @projectionName AND stream_id = @streamId
                    FOR UPDATE
                    """,
                    connection,
                    transaction))
                {
                    lockCursor.Parameters.AddWithValue("projectionName", projection.Name);
                    lockCursor.Parameters.AddWithValue("streamId", streamId);
                    await lockCursor.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                }

                await projection.ResetAsync(events, connection, transaction, cancellationToken)
                    .ConfigureAwait(false);

                await using (var deleteReceipts = new NpgsqlCommand(
                    """
                    DELETE FROM projection_event_receipts
                    WHERE projection_name = @projectionName AND stream_id = @streamId
                    """,
                    connection,
                    transaction))
                {
                    deleteReceipts.Parameters.AddWithValue("projectionName", projection.Name);
                    deleteReceipts.Parameters.AddWithValue("streamId", streamId);
                    await deleteReceipts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var resetCursor = new NpgsqlCommand(
                    """
                    UPDATE projection_cursors
                    SET stream_version = 0
                    WHERE projection_name = @projectionName AND stream_id = @streamId
                    """,
                    connection,
                    transaction))
                {
                    resetCursor.Parameters.AddWithValue("projectionName", projection.Name);
                    resetCursor.Parameters.AddWithValue("streamId", streamId);
                    await resetCursor.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }

                projection.CompleteRebuild();
                throw;
            }

            try
            {
                while (true)
                {
                    var observedVersion = await eventStore.GetVersionAsync(streamId, cancellationToken)
                        .ConfigureAwait(false);
                    if (observedVersion.IsFailure)
                    {
                        throw new InvalidOperationException(observedVersion.Error.Message);
                    }

                    await ProcessProjectionAsync(projection, streamId, cancellationToken).ConfigureAwait(false);
                    var currentVersion = await eventStore.GetVersionAsync(streamId, cancellationToken)
                        .ConfigureAwait(false);
                    if (currentVersion.IsFailure)
                    {
                        throw new InvalidOperationException(currentVersion.Error.Message);
                    }

                    if (currentVersion.Value == observedVersion.Value)
                    {
                        break;
                    }
                }
            }
            finally
            {
                projection.CompleteRebuild();
            }
        }
    }

    public async Task RecoverAllStreamsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var streamId in await GetStreamIdsAsync(cancellationToken).ConfigureAwait(false))
        {
            await RecoverStreamAsync(streamId, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RecoverStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        foreach (var projection in _projections.OfType<IRebuildableOrderedProjection>()
                     .Where(p => p.HandlesStream(streamId)))
        {
            var cursorVersion = await GetCursorVersionAsync(
                    projection.Name,
                    streamId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (cursorVersion == 0)
            {
                var streamVersion = await eventStore.GetVersionAsync(streamId, cancellationToken)
                    .ConfigureAwait(false);
                if (streamVersion.IsFailure)
                {
                    throw new InvalidOperationException(streamVersion.Error.Message);
                }

                if (streamVersion.Value > 0)
                {
                    var events = await eventStore.GetEventsInRangeAsync(
                            streamId,
                            1,
                            streamVersion.Value,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (events.IsFailure)
                    {
                        throw new InvalidOperationException(events.Error.Message);
                    }

                    if (projection.RequiresTombstoneAwareRebuild(events.Value))
                    {
                        await RebuildProjectionsAsync([projection], streamId, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
        }

        await ProcessStreamAsync(streamId, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_projections.Length == 0)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var streamIds = await GetStreamIdsAsync(stoppingToken).ConfigureAwait(false);
                foreach (var streamId in streamIds)
                {
                    try
                    {
                        await RecoverStreamAsync(streamId, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        logger.LogError(
                            exception,
                            "Ordered projection processing stopped for stream {StreamId}",
                            streamId);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Ordered projection stream scan failed");
            }

            await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task ProcessProjectionAsync(
        IOrderedProjection projection,
        string streamId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var cursorVersion = 0L;

        try
        {
            await using (var initializeCursor = new NpgsqlCommand(
                """
                INSERT INTO projection_cursors(projection_name, stream_id, stream_version)
                VALUES (@projectionName, @streamId, 0)
                ON CONFLICT (projection_name, stream_id) DO NOTHING
                """,
                connection,
                transaction))
            {
                initializeCursor.Parameters.AddWithValue("projectionName", projection.Name);
                initializeCursor.Parameters.AddWithValue("streamId", streamId);
                await initializeCursor.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var lockCursor = new NpgsqlCommand(
                """
                SELECT stream_version
                FROM projection_cursors
                WHERE projection_name = @projectionName AND stream_id = @streamId
                FOR UPDATE
                """,
                connection,
                transaction))
            {
                lockCursor.Parameters.AddWithValue("projectionName", projection.Name);
                lockCursor.Parameters.AddWithValue("streamId", streamId);
                var cursorValue = await lockCursor.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (cursorValue is not long lockedVersion)
                {
                    throw new InvalidOperationException(
                        $"Projection cursor '{projection.Name}' for stream '{streamId}' could not be locked.");
                }

                cursorVersion = lockedVersion;
            }

            var currentVersionResult = await eventStore.GetVersionAsync(streamId, cancellationToken)
                .ConfigureAwait(false);
            if (currentVersionResult.IsFailure)
            {
                throw new InvalidOperationException(
                    $"Could not read event stream '{streamId}' version: {currentVersionResult.Error.Message}");
            }

            var currentVersion = currentVersionResult.Value;
            if (currentVersion < cursorVersion)
            {
                throw new InvalidOperationException(
                    $"Projection cursor '{projection.Name}' for stream '{streamId}' is ahead of the event store.");
            }

            if (currentVersion == cursorVersion)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var firstVersion = checked(cursorVersion + 1);
            var eventsResult = await eventStore.GetEventsInRangeAsync(
                    streamId,
                    firstVersion,
                    currentVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            if (eventsResult.IsFailure)
            {
                throw new InvalidOperationException(
                    $"Could not read events for stream '{streamId}' from version {firstVersion}: " +
                    eventsResult.Error.Message);
            }

            foreach (var domainEvent in eventsResult.Value)
            {
                var expectedVersion = checked(cursorVersion + 1);
                if (!string.Equals(domainEvent.AggregateId, streamId, StringComparison.Ordinal)
                    || domainEvent.AggregateVersion != expectedVersion)
                {
                    throw new InvalidOperationException(
                        $"Projection '{projection.Name}' expected stream '{streamId}' version {expectedVersion}, " +
                        $"but received event {domainEvent.EventId} for stream '{domainEvent.AggregateId}' " +
                        $"version {domainEvent.AggregateVersion}.");
                }

                if (await HasMatchingReceiptAsync(
                        connection,
                        transaction,
                        projection.Name,
                        streamId,
                        domainEvent,
                        cancellationToken)
                    .ConfigureAwait(false))
                {
                    logger.LogWarning(
                        "Skipping duplicate projection receipt for {ProjectionName} {StreamId} version {Version}",
                        projection.Name,
                        streamId,
                        expectedVersion);
                }
                else
                {
                    await writeInterceptor.AfterWriteAsync(
                            ProjectionWriteStage.BeforeProjectionApply,
                            projection.Name,
                            streamId,
                            expectedVersion,
                            cancellationToken)
                        .ConfigureAwait(false);
                    await projection.ApplyAsync(domainEvent, connection, transaction, cancellationToken)
                        .ConfigureAwait(false);
                    await writeInterceptor.AfterWriteAsync(
                            ProjectionWriteStage.ProjectionApplied,
                            projection.Name,
                            streamId,
                            expectedVersion,
                            cancellationToken)
                        .ConfigureAwait(false);

                    await WriteReceiptAsync(
                            connection,
                            transaction,
                            projection.Name,
                            streamId,
                            domainEvent,
                            cancellationToken)
                        .ConfigureAwait(false);
                    await writeInterceptor.AfterWriteAsync(
                            ProjectionWriteStage.ReceiptWritten,
                            projection.Name,
                            streamId,
                            expectedVersion,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                await AdvanceCursorAsync(
                        connection,
                        transaction,
                        projection.Name,
                        streamId,
                        cursorVersion,
                        expectedVersion,
                        cancellationToken)
                    .ConfigureAwait(false);
                await writeInterceptor.AfterWriteAsync(
                        ProjectionWriteStage.CursorAdvanced,
                        projection.Name,
                        streamId,
                        expectedVersion,
                        cancellationToken)
                    .ConfigureAwait(false);
                cursorVersion = expectedVersion;
            }

            if (cursorVersion != currentVersion)
            {
                throw new InvalidOperationException(
                    $"Projection '{projection.Name}' stopped at version {cursorVersion} of stream '{streamId}', " +
                    $"but the event store reports version {currentVersion}.");
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await writeInterceptor.AfterWriteAsync(
                    ProjectionWriteStage.TransactionCommitted,
                    projection.Name,
                    streamId,
                    cursorVersion,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception rollbackException)
            {
                logger.LogError(
                    rollbackException,
                    "Rollback failed for projection {ProjectionName} and stream {StreamId}",
                    projection.Name,
                    streamId);
            }

            logger.LogError(
                exception,
                "Projection {ProjectionName} stopped for stream {StreamId} at cursor {StreamVersion}",
                projection.Name,
                streamId,
                cursorVersion);
            throw;
        }
    }

    private async Task<bool> HasMatchingReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string projectionName,
        string streamId,
        IDomainEvent domainEvent,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT event_id, stream_id, stream_version
            FROM projection_event_receipts
            WHERE projection_name = @projectionName
                AND (event_id = @eventId OR (stream_id = @streamId AND stream_version = @streamVersion))
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("projectionName", projectionName);
        command.Parameters.AddWithValue("eventId", domainEvent.EventId);
        command.Parameters.AddWithValue("streamId", streamId);
        command.Parameters.AddWithValue("streamVersion", domainEvent.AggregateVersion);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var matches = reader.GetGuid(0) == domainEvent.EventId
            && string.Equals(reader.GetString(1), streamId, StringComparison.Ordinal)
            && reader.GetInt64(2) == domainEvent.AggregateVersion;
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            matches = false;
        }

        if (!matches)
        {
            throw new InvalidOperationException(
                $"Projection receipt mismatch for '{projectionName}' stream '{streamId}' " +
                $"version {domainEvent.AggregateVersion} event {domainEvent.EventId}.");
        }

        return true;
    }

    private static async Task WriteReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string projectionName,
        string streamId,
        IDomainEvent domainEvent,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO projection_event_receipts(projection_name, event_id, stream_id, stream_version)
            VALUES (@projectionName, @eventId, @streamId, @streamVersion)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("projectionName", projectionName);
        command.Parameters.AddWithValue("eventId", domainEvent.EventId);
        command.Parameters.AddWithValue("streamId", streamId);
        command.Parameters.AddWithValue("streamVersion", domainEvent.AggregateVersion);
        var affectedRows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affectedRows != 1)
        {
            throw new InvalidOperationException(
                $"Writing the receipt for projection '{projectionName}' stream '{streamId}' " +
                $"version {domainEvent.AggregateVersion} affected {affectedRows} rows.");
        }
    }

    private static async Task AdvanceCursorAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string projectionName,
        string streamId,
        long previousVersion,
        long nextVersion,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE projection_cursors
            SET stream_version = @nextVersion
            WHERE projection_name = @projectionName
                AND stream_id = @streamId
                AND stream_version = @previousVersion
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("nextVersion", nextVersion);
        command.Parameters.AddWithValue("projectionName", projectionName);
        command.Parameters.AddWithValue("streamId", streamId);
        command.Parameters.AddWithValue("previousVersion", previousVersion);
        var affectedRows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affectedRows != 1)
        {
            throw new InvalidOperationException(
                $"Advancing projection cursor '{projectionName}' for stream '{streamId}' " +
                $"from version {previousVersion} affected {affectedRows} rows.");
        }
    }

    private async Task<string[]> GetStreamIdsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT DISTINCT stream_id FROM event_store ORDER BY stream_id",
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var streamIds = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            streamIds.Add(reader.GetString(0));
        }

        return streamIds.ToArray();
    }

    private async Task<long> GetCursorVersionAsync(
        string projectionName,
        string streamId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT stream_version
            FROM projection_cursors
            WHERE projection_name = @projectionName AND stream_id = @streamId
            """,
            connection);
        command.Parameters.AddWithValue("projectionName", projectionName);
        command.Parameters.AddWithValue("streamId", streamId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long version ? version : 0;
    }

    private static IOrderedProjection[] ValidateProjections(IEnumerable<IOrderedProjection> projections)
    {
        ArgumentNullException.ThrowIfNull(projections);
        var result = projections.ToArray();
        if (result.Any(projection => string.IsNullOrWhiteSpace(projection.Name)))
        {
            throw new ArgumentException("Projection names must not be empty.", nameof(projections));
        }

        if (result.Select(projection => projection.Name).Distinct(StringComparer.Ordinal).Count() != result.Length)
        {
            throw new ArgumentException("Projection names must be unique.", nameof(projections));
        }

        return result;
    }
}
