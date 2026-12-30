using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Security;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;
using Npgsql;
using NpgsqlTypes;

namespace AiCs.Infrastructure.Persistence;

public sealed class UserProjectionApplier(
    IEventStore eventStore,
    IAggregateDataKeyStore keyStore,
    IEventPayloadProtector payloadProtector,
    IProjectionWriteInterceptor writeInterceptor) : IRebuildableOrderedProjection
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private RebuildContext? _rebuildContext;

    public string Name => "users";

    public bool HandlesStream(string streamId) => streamId == UserAggregate.IdentityStreamId;

    public bool RequiresTombstoneAwareRebuild(IReadOnlyList<IDomainEvent> events) =>
        events.Any(domainEvent => domainEvent is UserErasedEvent);

    public async Task ResetAsync(
        IReadOnlyList<IDomainEvent> events,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (events.Any(domainEvent =>
            !string.Equals(domainEvent.AggregateId, UserAggregate.IdentityStreamId, StringComparison.Ordinal)
            || domainEvent.AggregateVersion < 1))
        {
            throw new InvalidOperationException("The identity stream contains invalid events for rebuild.");
        }

        var tombstones = events
            .OfType<UserErasedEvent>()
            .GroupBy(domainEvent => domainEvent.UserId)
            .ToDictionary(group => group.Key, group => group.Max(domainEvent => domainEvent.UserVersion));
        var fixedHead = events.Count == 0 ? 0 : events[^1].AggregateVersion;
        Volatile.Write(ref _rebuildContext, new RebuildContext(fixedHead, tombstones));

        await using var command = new NpgsqlCommand("DELETE FROM users", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public void CompleteRebuild() => Volatile.Write(ref _rebuildContext, null);

    public async Task ApplyAsync(
        IDomainEvent domainEvent,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (domainEvent is not (UserCreatedEvent or UserProfileUpdatedEvent
            or UserPasswordChangedEvent or UserErasedEvent))
        {
            return;
        }

        if (!string.Equals(domainEvent.AggregateId, UserAggregate.IdentityStreamId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("User events must be stored in the identity stream.");
        }

        var userId = GetUserId(domainEvent);
        var historyResult = await GetUserHistoryAsync(
                userId,
                domainEvent.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (historyResult.IsFailure)
        {
            throw new InvalidOperationException(historyResult.Error.Message);
        }

        var history = historyResult.Value;
        var expectedUserVersion = history.Count + 1L;
        if (GetUserVersion(domainEvent) != expectedUserVersion
            || (history.Count == 0 && domainEvent is not UserCreatedEvent)
            || (history.Any(item => item is UserErasedEvent)))
        {
            throw new InvalidOperationException(
                $"User {userId} event version is not the next per-user version.");
        }

        if (domainEvent is UserCreatedEvent created)
        {
            if (created.UserVersion != 1)
            {
                throw new InvalidOperationException("A user create event must have UserVersion 1.");
            }

            if (await HasFutureEraseAsync(created, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var payload = await UnprotectAsync<UserCreatedPayload>(
                    created.UserId,
                    created.UserVersion,
                    UserCreatedEvent.EventName,
                    created.ProtectedPayload,
                    cancellationToken)
                .ConfigureAwait(false);
            await InsertUserAsync(connection, transaction, created, payload, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (domainEvent is UserProfileUpdatedEvent profile)
        {
            if (await HasFutureEraseAsync(profile, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var payload = await UnprotectAsync<UserProfileUpdatedPayload>(
                    profile.UserId,
                    profile.UserVersion,
                    UserProfileUpdatedEvent.EventName,
                    profile.ProtectedPayload,
                    cancellationToken)
                .ConfigureAwait(false);
            await UpdateProfileAsync(connection, transaction, profile, payload, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (domainEvent is UserPasswordChangedEvent passwordChanged)
        {
            if (await HasFutureEraseAsync(passwordChanged, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var payload = await UnprotectAsync<UserPasswordChangedPayload>(
                    passwordChanged.UserId,
                    passwordChanged.UserVersion,
                    UserPasswordChangedEvent.EventName,
                    passwordChanged.ProtectedPayload,
                    cancellationToken)
                .ConfigureAwait(false);
            await UpdatePasswordAsync(connection, transaction, passwordChanged, payload, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (domainEvent is UserErasedEvent erased)
        {
            await DeleteUserAsync(connection, transaction, erased, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<Result<IReadOnlyList<IDomainEvent>>> GetUserHistoryAsync(
        long userId,
        long currentStreamVersion,
        CancellationToken cancellationToken)
    {
        if (currentStreamVersion <= 1)
        {
            return Result.Success<IReadOnlyList<IDomainEvent>>([]);
        }

        var previous = await eventStore.GetEventsInRangeAsync(
                UserAggregate.IdentityStreamId,
                1,
                currentStreamVersion - 1,
                cancellationToken)
            .ConfigureAwait(false);
        if (previous.IsFailure)
        {
            return Result.Failure<IReadOnlyList<IDomainEvent>>(previous.Error);
        }

        var history = previous.Value
            .Where(domainEvent => IsUserEvent(domainEvent) && GetUserId(domainEvent) == userId)
            .ToArray();
        for (var index = 0; index < history.Length; index++)
        {
            if (GetUserVersion(history[index]) != index + 1L
                || (index == 0 && history[index] is not UserCreatedEvent)
                || (index > 0 && history[index] is UserCreatedEvent))
            {
                return Result.Failure<IReadOnlyList<IDomainEvent>>(Error.Failure(
                    "user.history.invalid",
                    "The user event history is inconsistent."));
            }
        }

        return Result.Success<IReadOnlyList<IDomainEvent>>(history);
    }

    private Task<bool> HasFutureEraseAsync(
        IDomainEvent domainEvent,
        CancellationToken cancellationToken)
    {
        var rebuildContext = Volatile.Read(ref _rebuildContext);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(rebuildContext is not null
            && domainEvent.AggregateVersion <= rebuildContext.HeadVersion
            && rebuildContext.Tombstones.TryGetValue(GetUserId(domainEvent), out var eraseVersion)
            && eraseVersion > GetUserVersion(domainEvent));
    }

    private async Task<T> UnprotectAsync<T>(
        long userId,
        long userVersion,
        string eventType,
        AiCs.Domain.Users.Events.ProtectedPayload payload,
        CancellationToken cancellationToken)
    {
        var key = await keyStore.GetAsync(
                UserAggregate.AggregateType,
                FormatId(userId),
                cancellationToken)
            .ConfigureAwait(false);
        if (key.IsFailure)
        {
            throw new InvalidOperationException(key.Error.Message);
        }

        try
        {
            var plaintext = payloadProtector.Unprotect(
                UserAggregate.AggregateType,
                FormatId(userId),
                eventType,
                userVersion,
                payload,
                key.Value);
            if (plaintext.IsFailure)
            {
                throw new InvalidOperationException(plaintext.Error.Message);
            }

            try
            {
                return JsonSerializer.Deserialize<T>(plaintext.Value, JsonOptions)
                    ?? throw new InvalidOperationException("A user event payload deserialized to null.");
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException("A user event payload is invalid.", exception);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext.Value);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key.Value);
        }
    }

    private static async Task InsertUserAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UserCreatedEvent created,
        UserCreatedPayload payload,
        CancellationToken cancellationToken)
    {
        var permissions = NormalizeStoredPermissions(payload.Role, payload.Permissions);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO users(
                id, username, password_hash, role, permissions, avatar_url, nickname, email,
                receive_ai_conversations, created_at, updated_at, aggregate_version)
            VALUES (
                @id, @username, @passwordHash, @role, @permissions, @avatarUrl, @nickname, @email,
                @receiveAiConversations, @createdAt, @updatedAt, @userVersion)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("id", created.UserId);
        command.Parameters.AddWithValue("username", payload.Username);
        command.Parameters.AddWithValue("passwordHash", payload.PasswordHash);
        command.Parameters.AddWithValue("role", payload.Role);
        command.Parameters.Add(new NpgsqlParameter("permissions", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(permissions, JsonOptions)
        });
        command.Parameters.AddWithValue("avatarUrl", payload.AvatarUrl);
        command.Parameters.AddWithValue("nickname", payload.Nickname);
        command.Parameters.AddWithValue("email", payload.Email);
        command.Parameters.AddWithValue("receiveAiConversations", payload.ReceiveAiConversations);
        command.Parameters.AddWithValue("createdAt", created.OccurredOn);
        command.Parameters.AddWithValue("updatedAt", created.OccurredOn);
        command.Parameters.AddWithValue("userVersion", created.UserVersion);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpdateProfileAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UserProfileUpdatedEvent updated,
        UserProfileUpdatedPayload payload,
        CancellationToken cancellationToken)
    {
        var permissions = payload.Permissions is null
            ? null
            : JsonSerializer.Serialize(NormalizeStoredPermissions(payload.Role ?? "agent", payload.Permissions), JsonOptions);
        await using var command = new NpgsqlCommand(
            """
            UPDATE users
            SET role = COALESCE(@role, role),
                permissions = COALESCE(@permissions, permissions),
                nickname = COALESCE(@nickname, nickname),
                email = COALESCE(@email, email),
                receive_ai_conversations = COALESCE(@receiveAiConversations, receive_ai_conversations),
                updated_at = @updatedAt,
                aggregate_version = @userVersion
            WHERE id = @id AND aggregate_version = @expectedVersion
            """,
            connection,
            transaction);
        AddNullableText(command, "role", payload.Role);
        command.Parameters.Add(new NpgsqlParameter("permissions", NpgsqlDbType.Jsonb)
        {
            Value = permissions is null ? DBNull.Value : permissions
        });
        AddNullableText(command, "nickname", payload.Nickname);
        AddNullableText(command, "email", payload.Email);
        command.Parameters.Add(new NpgsqlParameter("receiveAiConversations", NpgsqlDbType.Boolean)
        {
            Value = payload.ReceiveAiConversations.HasValue
                ? payload.ReceiveAiConversations.Value
                : DBNull.Value
        });
        command.Parameters.AddWithValue("updatedAt", updated.OccurredOn);
        command.Parameters.AddWithValue("userVersion", updated.UserVersion);
        command.Parameters.AddWithValue("expectedVersion", updated.UserVersion - 1);
        command.Parameters.AddWithValue("id", updated.UserId);
        await RequireSingleRowAsync(command, "profile update", cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpdatePasswordAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UserPasswordChangedEvent updated,
        UserPasswordChangedPayload payload,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE users
            SET password_hash = @passwordHash, updated_at = @updatedAt, aggregate_version = @userVersion
            WHERE id = @id AND aggregate_version = @expectedVersion
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("passwordHash", payload.PasswordHash);
        command.Parameters.AddWithValue("updatedAt", updated.OccurredOn);
        command.Parameters.AddWithValue("userVersion", updated.UserVersion);
        command.Parameters.AddWithValue("expectedVersion", updated.UserVersion - 1);
        command.Parameters.AddWithValue("id", updated.UserId);
        await RequireSingleRowAsync(command, "password update", cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteUserAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UserErasedEvent erased,
        CancellationToken cancellationToken)
    {
        var missingProjectionAllowed = IsMatchingRebuildErasure(erased);
        long? projectedVersion;
        await using (var readProjection = new NpgsqlCommand(
            "SELECT aggregate_version FROM users WHERE id = @id FOR UPDATE",
            connection,
            transaction))
        {
            readProjection.Parameters.AddWithValue("id", erased.UserId);
            var value = await readProjection.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            projectedVersion = value is long version ? version : null;
        }

        if (!projectedVersion.HasValue && !missingProjectionAllowed)
        {
            throw new InvalidOperationException(
                $"User {erased.UserId} erasure expected a projection at version {erased.UserVersion - 1}, " +
                "but no projection exists.");
        }

        if (projectedVersion.HasValue && projectedVersion.Value != erased.UserVersion - 1)
        {
            throw new InvalidOperationException(
                $"User {erased.UserId} erasure expected version {erased.UserVersion - 1} " +
                $"but the projection is at version {projectedVersion.Value}.");
        }

        await using var delete = new NpgsqlCommand(
            """
            DELETE FROM users
            WHERE id = @id AND aggregate_version = @expectedVersion
            """,
            connection,
            transaction);
        delete.Parameters.AddWithValue("id", erased.UserId);
        delete.Parameters.AddWithValue("expectedVersion", erased.UserVersion - 1);
        var deletedRows = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if ((projectedVersion.HasValue && deletedRows != 1)
            || (!projectedVersion.HasValue && deletedRows != 0))
        {
            throw new InvalidOperationException("User erasure did not remove the expected projection row.");
        }

        await writeInterceptor.AfterWriteAsync(
                ProjectionWriteStage.UserRowDeleted,
                Name,
                UserAggregate.IdentityStreamId,
                erased.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);

        var destroy = await keyStore.DestroyAsync(
                UserAggregate.AggregateType,
                FormatId(erased.UserId),
                transaction,
                cancellationToken)
            .ConfigureAwait(false);
        if (destroy.IsFailure)
        {
            throw new InvalidOperationException(destroy.Error.Message);
        }

        await writeInterceptor.AfterWriteAsync(
                ProjectionWriteStage.UserDataKeyDestroyed,
                Name,
                UserAggregate.IdentityStreamId,
                erased.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private bool IsMatchingRebuildErasure(UserErasedEvent erased)
    {
        var rebuildContext = Volatile.Read(ref _rebuildContext);
        return rebuildContext is not null
            && erased.AggregateVersion <= rebuildContext.HeadVersion
            && rebuildContext.Tombstones.TryGetValue(erased.UserId, out var erasedUserVersion)
            && erased.UserVersion == erasedUserVersion;
    }

    private static async Task RequireSingleRowAsync(
        NpgsqlCommand command,
        string operation,
        CancellationToken cancellationToken)
    {
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"User projection {operation} expected one matching row but changed {affected} rows.");
        }
    }

    private static void AddNullableText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text)
        {
            Value = value is null ? DBNull.Value : value
        });

    private static IReadOnlyList<string> NormalizeStoredPermissions(
        string role,
        IEnumerable<string> permissions)
    {
        var result = PermissionSet.ForRole(role, permissions);
        if (result.IsFailure)
        {
            throw new InvalidOperationException(result.Error.Message);
        }

        return string.Equals(role, "admin", StringComparison.Ordinal)
            ? Array.Empty<string>()
            : result.Value.Values;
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

    private static long GetUserVersion(IDomainEvent domainEvent) =>
        domainEvent switch
        {
            UserCreatedEvent created => created.UserVersion,
            UserProfileUpdatedEvent updated => updated.UserVersion,
            UserPasswordChangedEvent passwordChanged => passwordChanged.UserVersion,
            UserErasedEvent erased => erased.UserVersion,
            _ => -1
        };

    private static string FormatId(long id) => id.ToString(CultureInfo.InvariantCulture);

    private sealed record RebuildContext(long HeadVersion, IReadOnlyDictionary<long, long> Tombstones);
}
