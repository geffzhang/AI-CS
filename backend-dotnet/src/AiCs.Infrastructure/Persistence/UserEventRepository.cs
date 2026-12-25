using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiCs.Application.Users;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Security;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class UserEventRepository(
    IEventStore eventStore,
    NpgsqlDataSource dataSource,
    IAggregateDataKeyStore keyStore,
    IEventPayloadProtector payloadProtector,
    ProjectionBarrier projectionBarrier) : IUserEventRepository
{
    private const string ProjectionName = "users";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<Result<UserAggregate>> LoadAsync(long id, CancellationToken cancellationToken)
    {
        if (id <= 0)
        {
            return NotFound<UserAggregate>();
        }

        var streamVersion = await GetIdentityStreamVersionAsync(cancellationToken).ConfigureAwait(false);
        if (streamVersion.IsFailure)
        {
            return Result.Failure<UserAggregate>(streamVersion.Error);
        }

        if (streamVersion.Value == 0)
        {
            return NotFound<UserAggregate>();
        }

        var eventsResult = await eventStore.GetEventsInRangeAsync(
                UserAggregate.IdentityStreamId,
                1,
                streamVersion.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (eventsResult.IsFailure)
        {
            return Result.Failure<UserAggregate>(eventsResult.Error);
        }

        var events = eventsResult.Value;
        if (!ValidateStream(events, streamVersion.Value))
        {
            return InvalidHistory<UserAggregate>();
        }

        var userEvents = events
            .Where(domainEvent => IsUserEvent(domainEvent) && GetUserId(domainEvent) == id)
            .ToArray();
        if (userEvents.Length == 0)
        {
            return NotFound<UserAggregate>();
        }

        if (!ValidateUserVersions(userEvents))
        {
            return InvalidHistory<UserAggregate>();
        }

        if (userEvents[^1] is UserErasedEvent)
        {
            return NotFound<UserAggregate>();
        }

        if (userEvents[0] is not UserCreatedEvent created)
        {
            return InvalidHistory<UserAggregate>();
        }

        var keyResult = await keyStore.GetAsync(
                UserAggregate.AggregateType,
                FormatId(id),
                cancellationToken)
            .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<UserAggregate>(keyResult.Error);
        }

        var dataKey = keyResult.Value;
        try
        {
            var createPayload = Unprotect<UserCreatedPayload>(
                created.EventId,
                created.UserId,
                created.UserVersion,
                created.AggregateVersion,
                UserCreatedEvent.EventName,
                created.ProtectedPayload,
                dataKey);
            if (createPayload.IsFailure)
            {
                return Result.Failure<UserAggregate>(createPayload.Error);
            }

            var aggregateResult = UserAggregate.Restore(
                id,
                createPayload.Value.Username,
                createPayload.Value.PasswordHash,
                createPayload.Value.Role,
                createPayload.Value.Permissions,
                createPayload.Value.AvatarUrl,
                createPayload.Value.Nickname,
                createPayload.Value.Email,
                createPayload.Value.ReceiveAiConversations,
                created.OccurredOn,
                created.OccurredOn,
                created.UserVersion,
                created.AggregateVersion,
                false);
            if (aggregateResult.IsFailure)
            {
                return Result.Failure<UserAggregate>(aggregateResult.Error);
            }

            var aggregate = aggregateResult.Value;
            foreach (var domainEvent in userEvents.Skip(1))
            {
                Result apply;
                switch (domainEvent)
                {
                    case UserProfileUpdatedEvent profile:
                    {
                        var payload = Unprotect<UserProfileUpdatedPayload>(
                            profile.EventId,
                            profile.UserId,
                            profile.UserVersion,
                            profile.AggregateVersion,
                            UserProfileUpdatedEvent.EventName,
                            profile.ProtectedPayload,
                            dataKey);
                        if (payload.IsFailure)
                        {
                            return Result.Failure<UserAggregate>(payload.Error);
                        }

                        apply = aggregate.RestoreProfile(
                            payload.Value.Role,
                            payload.Value.Permissions,
                            payload.Value.Nickname,
                            payload.Value.Email,
                            payload.Value.ReceiveAiConversations,
                            profile.OccurredOn,
                            profile.UserVersion,
                            profile.AggregateVersion);
                        break;
                    }

                    case UserPasswordChangedEvent passwordChanged:
                    {
                        var payload = Unprotect<UserPasswordChangedPayload>(
                            passwordChanged.EventId,
                            passwordChanged.UserId,
                            passwordChanged.UserVersion,
                            passwordChanged.AggregateVersion,
                            UserPasswordChangedEvent.EventName,
                            passwordChanged.ProtectedPayload,
                            dataKey);
                        if (payload.IsFailure)
                        {
                            return Result.Failure<UserAggregate>(payload.Error);
                        }

                        apply = aggregate.RestorePassword(
                            payload.Value.PasswordHash,
                            passwordChanged.OccurredOn,
                            passwordChanged.UserVersion,
                            passwordChanged.AggregateVersion);
                        break;
                    }

                    case UserErasedEvent:
                        return NotFound<UserAggregate>();

                    default:
                        return InvalidHistory<UserAggregate>();
                }

                if (apply.IsFailure)
                {
                    return Result.Failure<UserAggregate>(apply.Error);
                }
            }

            aggregate.AdvanceStreamVersion(streamVersion.Value);
            return Result.Success(aggregate);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public async Task<Result> AppendAsync(
        UserAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (expectedVersion < 0
            || aggregate.PendingEvents.Count != 1
            || aggregate.StreamVersion != checked(expectedVersion + 1))
        {
            return Result.Failure(Error.Validation(
                "user.event_store.invalid_append",
                "A user command must append exactly one event at the next identity stream version."));
        }

        var pendingEvent = aggregate.PendingEvents[0];
        if (!string.Equals(pendingEvent.AggregateId, UserAggregate.IdentityStreamId, StringComparison.Ordinal)
            || pendingEvent.AggregateVersion != checked(expectedVersion + 1))
        {
            return Result.Failure(Error.Validation(
                "user.event_store.invalid_append",
                "The event does not match the expected identity stream version."));
        }

        var append = await eventStore.AppendEventsAsync(
                UserAggregate.IdentityStreamId,
                [pendingEvent],
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsSuccess)
        {
            return Result.Success();
        }

        var occupied = await eventStore.GetEventsInRangeAsync(
                UserAggregate.IdentityStreamId,
                checked(expectedVersion + 1),
                checked(expectedVersion + 1),
                cancellationToken)
            .ConfigureAwait(false);
        if (occupied.IsSuccess && occupied.Value.Count == 1)
        {
            return occupied.Value[0].EventId == pendingEvent.EventId
                ? Result.Success()
                : AppendConflict();
        }

        var currentVersion = await GetIdentityStreamVersionAsync(cancellationToken).ConfigureAwait(false);
        if (currentVersion.IsSuccess && currentVersion.Value == expectedVersion)
        {
            return AppendConflict();
        }

        return Result.Failure(Error.Failure(
            "user.event_store.outcome_unknown",
            "The identity event append result could not be confirmed."));
    }

    public async Task<Result<IdentityWriteSnapshot>> ReadWriteSnapshotAsync(
        string? username,
        long? userId,
        long? callerId,
        CancellationToken cancellationToken)
    {
        var streamVersion = await GetIdentityStreamVersionAsync(cancellationToken).ConfigureAwait(false);
        if (streamVersion.IsFailure)
        {
            return Result.Failure<IdentityWriteSnapshot>(streamVersion.Error);
        }

        var barrierResult = await projectionBarrier.WaitAsync(
                UserAggregate.IdentityStreamId,
                streamVersion.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (barrierResult.IsFailure)
        {
            return Result.Failure<IdentityWriteSnapshot>(barrierResult.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                    System.Data.IsolationLevel.RepeatableRead,
                    cancellationToken)
                .ConfigureAwait(false);

            var projectionVersion = await ReadProjectionVersionAsync(
                connection,
                transaction,
                cancellationToken).ConfigureAwait(false);
            if (projectionVersion != streamVersion.Value)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return StaleSnapshot<IdentityWriteSnapshot>();
            }

            var usernameExists = false;
            if (username is not null)
            {
                await using var usernameCommand = new NpgsqlCommand(
                    "SELECT EXISTS (SELECT 1 FROM users WHERE username = @username)",
                    connection,
                    transaction);
                usernameCommand.Parameters.AddWithValue("username", username);
                usernameExists = (bool)(await usernameCommand.ExecuteScalarAsync(cancellationToken)
                    .ConfigureAwait(false))!;
            }

            long? userVersion = null;
            string? userRole = null;
            if (userId.HasValue)
            {
                await using var userCommand = new NpgsqlCommand(
                    "SELECT aggregate_version, role FROM users WHERE id = @id",
                    connection,
                    transaction);
                userCommand.Parameters.AddWithValue("id", userId.Value);
                await using var reader = await userCommand.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    userVersion = reader.GetInt64(0);
                    userRole = reader.GetString(1);
                }
            }

            string? callerRole = null;
            if (callerId.HasValue)
            {
                if (callerId == userId)
                {
                    callerRole = userRole;
                }
                else
                {
                    await using var callerCommand = new NpgsqlCommand(
                        "SELECT role FROM users WHERE id = @id",
                        connection,
                        transaction);
                    callerCommand.Parameters.AddWithValue("id", callerId.Value);
                    callerRole = (string?)await callerCommand.ExecuteScalarAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success(new IdentityWriteSnapshot(
                streamVersion.Value,
                projectionVersion,
                usernameExists,
                userVersion,
                userRole,
                callerRole));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<IdentityWriteSnapshot>(Error.Failure(
                "user.snapshot.failed",
                "The identity write snapshot could not be read."));
        }
    }

    public async Task<Result<ProtectedPayload>> CreateProtectedPayloadAsync(
        long userId,
        string eventType,
        long userVersion,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken)
    {
        var keyResult = await keyStore.CreateAsync(
                UserAggregate.AggregateType,
                FormatId(userId),
                cancellationToken)
            .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<ProtectedPayload>(keyResult.Error);
        }

        var key = keyResult.Value;
        try
        {
            var payload = payloadProtector.Protect(
                UserAggregate.AggregateType,
                FormatId(userId),
                eventType,
                userVersion,
                plaintext.Span,
                key);
            return Result.Success(payload);
        }
        catch (Exception)
        {
            await CleanupUncommittedDataKeyAsync(userId, CancellationToken.None).ConfigureAwait(false);
            return Result.Failure<ProtectedPayload>(Error.Failure(
                "user.payload.protect_failed",
                "The user event payload could not be protected."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long userId,
        string eventType,
        long userVersion,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken)
    {
        var keyResult = await keyStore.GetAsync(
                UserAggregate.AggregateType,
                FormatId(userId),
                cancellationToken)
            .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<ProtectedPayload>(keyResult.Error);
        }

        var key = keyResult.Value;
        try
        {
            return Result.Success(payloadProtector.Protect(
                UserAggregate.AggregateType,
                FormatId(userId),
                eventType,
                userVersion,
                plaintext.Span,
                key));
        }
        catch (Exception)
        {
            return Result.Failure<ProtectedPayload>(Error.Failure(
                "user.payload.protect_failed",
                "The user event payload could not be protected."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<Result> CleanupUncommittedDataKeyAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var destroy = await keyStore.DestroyAsync(
                UserAggregate.AggregateType,
                FormatId(userId),
                transaction,
                cancellationToken)
            .ConfigureAwait(false);
        if (destroy.IsFailure)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return Result.Failure(destroy.Error);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    public Task<Result> WaitForProjectionAsync(long streamVersion, CancellationToken cancellationToken) =>
        projectionBarrier.WaitAsync(UserAggregate.IdentityStreamId, streamVersion, cancellationToken);

    private async Task<Result<long>> GetIdentityStreamVersionAsync(CancellationToken cancellationToken)
    {
        var version = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId, cancellationToken)
            .ConfigureAwait(false);
        return version.IsSuccess
            ? version
            : Result.Failure<long>(version.Error);
    }

    private static async Task<long> ReadProjectionVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT stream_version
            FROM projection_cursors
            WHERE projection_name = @projectionName AND stream_id = @streamId
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("projectionName", ProjectionName);
        command.Parameters.AddWithValue("streamId", UserAggregate.IdentityStreamId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long version ? version : 0;
    }

    private Result<T> Unprotect<T>(
        Guid eventId,
        long userId,
        long userVersion,
        long aggregateVersion,
        string eventType,
        ProtectedPayload protectedPayload,
        byte[] dataKey)
    {
        var plaintext = payloadProtector.Unprotect(
            UserAggregate.AggregateType,
            FormatId(userId),
            eventType,
            userVersion,
            protectedPayload,
            dataKey);
        if (plaintext.IsFailure)
        {
            return Result.Failure<T>(plaintext.Error);
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(plaintext.Value, JsonOptions);
            return value is null
                ? Result.Failure<T>(Error.Failure(
                    "user.payload.invalid",
                    $"User event {eventId} at stream version {aggregateVersion} has an invalid payload."))
                : Result.Success(value);
        }
        catch (JsonException)
        {
            return Result.Failure<T>(Error.Failure(
                "user.payload.invalid",
                $"User event {eventId} at stream version {aggregateVersion} has an invalid payload."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext.Value);
        }
    }

    private static bool ValidateStream(IReadOnlyList<IDomainEvent> events, long streamVersion)
    {
        if (events.Count != streamVersion)
        {
            return false;
        }

        for (var index = 0; index < events.Count; index++)
        {
            if (!string.Equals(events[index].AggregateId, UserAggregate.IdentityStreamId, StringComparison.Ordinal)
                || events[index].AggregateVersion != index + 1)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidateUserVersions(IReadOnlyList<IDomainEvent> events)
    {
        if (events[0] is not UserCreatedEvent { UserVersion: 1 })
        {
            return false;
        }

        for (var index = 0; index < events.Count; index++)
        {
            var expectedVersion = index + 1L;
            var actualVersion = events[index] switch
            {
                UserCreatedEvent created => created.UserVersion,
                UserProfileUpdatedEvent updated => updated.UserVersion,
                UserPasswordChangedEvent changed => changed.UserVersion,
                UserErasedEvent erased => erased.UserVersion,
                _ => -1
            };
            if (actualVersion != expectedVersion
                || (index < events.Count - 1 && events[index] is UserErasedEvent))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUserEvent(IDomainEvent domainEvent) =>
        domainEvent is UserCreatedEvent or UserProfileUpdatedEvent or UserPasswordChangedEvent or UserErasedEvent;

    private static long GetUserId(IDomainEvent domainEvent) =>
        domainEvent switch
        {
            UserCreatedEvent created => created.UserId,
            UserProfileUpdatedEvent updated => updated.UserId,
            UserPasswordChangedEvent passwordChanged => passwordChanged.UserId,
            UserErasedEvent erased => erased.UserId,
            _ => -1
        };

    private static string FormatId(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static Result<T> NotFound<T>() =>
        Result.Failure<T>(Error.Failure("user.not_found", "用户不存在"));

    private static Result<T> InvalidHistory<T>() =>
        Result.Failure<T>(Error.Failure(
            "user.history.invalid",
            "The user event history is inconsistent."));

    private static Result<T> StaleSnapshot<T>() =>
        Result.Failure<T>(Error.Failure(
            "user.snapshot.stale",
            "The identity projection moved while the write snapshot was being read."));

    private static Result AppendConflict() =>
        Result.Failure(Error.Failure(
            "user.event_store.conflict",
            "The identity stream changed before the event could be appended."));
}

public sealed class PostgreSqlUserIdGenerator(NpgsqlDataSource dataSource) : IUserIdGenerator
{
    public async Task<Result<long>> NextAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT nextval('user_id_seq')", connection);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var id = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return id > 0
                ? Result.Success(id)
                : Result.Failure<long>(Error.Failure("user.id.invalid", "The user ID sequence returned an invalid ID."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<long>(Error.Failure(
                "user.id.unavailable",
                "The next user ID could not be allocated."));
        }
    }
}

public sealed class NoAgentConfigurationOwnershipTransfer : IAgentConfigurationOwnershipTransfer
{
    public Task<Result<long>> TransferAsync(
        long deletedUserId,
        long administratorId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Result.Success(0L));
    }
}
