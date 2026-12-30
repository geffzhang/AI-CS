using System.Text;
using System.Text.Json;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Application.Users;

public sealed class UserCommandService(
    IUserEventRepository eventRepository,
    IUserQueries userQueries,
    IUserIdGenerator userIdGenerator,
    IAgentConfigurationOwnershipTransfer ownershipTransfer)
{
    private const int MaximumPasswordBytes = 72;
    private const int MaximumAppendAttempts = 5;

    public static Result<string> HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || Encoding.UTF8.GetByteCount(password) > MaximumPasswordBytes)
        {
            return Result.Failure<string>(Error.Validation(
                "user.password.invalid",
                "A password between 1 and 72 UTF-8 bytes is required."));
        }

        try
        {
            return Result.Success(BCrypt.Net.BCrypt.HashPassword(password, workFactor: 10));
        }
        catch (ArgumentException)
        {
            return Result.Failure<string>(Error.Validation(
                "user.password.invalid",
                "The password could not be hashed."));
        }
    }

    public static bool VerifyPassword(string password, string passwordHash)
    {
        if (string.IsNullOrEmpty(password)
            || Encoding.UTF8.GetByteCount(password) > MaximumPasswordBytes
            || string.IsNullOrEmpty(passwordHash))
        {
            return false;
        }

        try
        {
            return BCrypt.Net.BCrypt.Verify(password, passwordHash);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public Task<Result<UserSummary>> CreateAgentAsync(
        string username,
        string password,
        string? role = null,
        CancellationToken cancellationToken = default) =>
        CreateUserAsync(username, password, string.IsNullOrEmpty(role) ? "agent" : role, ["chat"], null, null, cancellationToken);

    public async Task<Result<UserSummary>> CreateUserAsync(
        string username,
        string password,
        string role,
        IReadOnlyList<string>? permissions,
        string? nickname = null,
        string? email = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return Result.Failure<UserSummary>(Error.Validation(
                "user.create.required",
                "用户名和密码不能为空"));
        }

        if (role is not ("admin" or "agent"))
        {
            return Result.Failure<UserSummary>(Error.Validation(
                "user.role.invalid",
                "角色只能是 admin 或 agent"));
        }

        var passwordHash = HashPassword(password);
        if (passwordHash.IsFailure)
        {
            return Result.Failure<UserSummary>(passwordHash.Error);
        }

        var permissionSet = PermissionSet.ForRole(role, permissions);
        if (permissionSet.IsFailure)
        {
            return Result.Failure<UserSummary>(permissionSet.Error);
        }

        for (var attempt = 0; attempt < MaximumAppendAttempts; attempt++)
        {
            var snapshotResult = await eventRepository.ReadWriteSnapshotAsync(
                    username,
                    null,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (snapshotResult.IsFailure)
            {
                if (IsStaleSnapshot(snapshotResult.Error))
                {
                    continue;
                }

                return Result.Failure<UserSummary>(snapshotResult.Error);
            }

            var snapshot = snapshotResult.Value;
            if (snapshot.UsernameExists)
            {
                return UsernameExists<UserSummary>();
            }

            var idResult = await userIdGenerator.NextAsync(cancellationToken).ConfigureAwait(false);
            if (idResult.IsFailure)
            {
                return Result.Failure<UserSummary>(idResult.Error);
            }

            var now = DateTimeOffset.UtcNow;
            var normalizedNickname = nickname?.Trim() ?? string.Empty;
            var normalizedEmail = email?.Trim() ?? string.Empty;
            var storedPermissions = role == "admin" ? Array.Empty<string>() : permissionSet.Value.Values;
            var payload = new UserCreatedPayload(
                username,
                passwordHash.Value,
                role,
                storedPermissions,
                string.Empty,
                normalizedNickname,
                normalizedEmail,
                true);
            var protectedPayload = await eventRepository.CreateProtectedPayloadAsync(
                    idResult.Value,
                    UserCreatedEvent.EventName,
                    1,
                    JsonSerializer.SerializeToUtf8Bytes(payload),
                    cancellationToken)
                .ConfigureAwait(false);
            if (protectedPayload.IsFailure)
            {
                return Result.Failure<UserSummary>(protectedPayload.Error);
            }

            var aggregateResult = UserAggregate.Create(
                idResult.Value,
                username,
                passwordHash.Value,
                role,
                permissionSet.Value.Values,
                string.Empty,
                normalizedNickname,
                normalizedEmail,
                true,
                now,
                protectedPayload.Value,
                snapshot.StreamVersion);
            if (aggregateResult.IsFailure)
            {
                await eventRepository.CleanupUncommittedDataKeyAsync(idResult.Value, cancellationToken)
                    .ConfigureAwait(false);
                return Result.Failure<UserSummary>(aggregateResult.Error);
            }

            var aggregate = aggregateResult.Value;
            var append = await eventRepository.AppendAsync(
                    aggregate,
                    snapshot.StreamVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            if (append.IsFailure)
            {
                if (IsAppendConflict(append.Error))
                {
                    await eventRepository.CleanupUncommittedDataKeyAsync(idResult.Value, CancellationToken.None)
                        .ConfigureAwait(false);
                    continue;
                }

                return Result.Failure<UserSummary>(append.Error);
            }

            var projected = await eventRepository.WaitForProjectionAsync(
                    aggregate.StreamVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            return projected.IsFailure
                ? Result.Failure<UserSummary>(projected.Error)
                : Result.Success(ToSummary(aggregate));
        }

        return Result.Failure<UserSummary>(Error.Failure(
            "user.create.concurrent_modification",
            "The user could not be created because the identity stream kept changing."));
    }

    public async Task<Result<UserSummary>> UpdateUserAsync(
        long id,
        UserUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
        {
            return NotFound<UserSummary>();
        }

        for (var attempt = 0; attempt < MaximumAppendAttempts; attempt++)
        {
            var snapshotResult = await eventRepository.ReadWriteSnapshotAsync(
                    null,
                    id,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (snapshotResult.IsFailure)
            {
                if (IsStaleSnapshot(snapshotResult.Error))
                {
                    continue;
                }

                return Result.Failure<UserSummary>(snapshotResult.Error);
            }

            var snapshot = snapshotResult.Value;
            if (!snapshot.UserVersion.HasValue)
            {
                return NotFound<UserSummary>();
            }

            var load = await LoadAtSnapshotAsync(id, snapshot, cancellationToken).ConfigureAwait(false);
            if (load.IsFailure)
            {
                if (IsStaleSnapshot(load.Error))
                {
                    continue;
                }

                return Result.Failure<UserSummary>(load.Error);
            }

            var aggregate = load.Value;
            var role = request.Role is null ? null : request.Role.Trim();
            var nextRole = role ?? aggregate.Role;
            if (nextRole is not ("admin" or "agent"))
            {
                return Result.Failure<UserSummary>(Error.Validation(
                    "user.role.invalid",
                    "角色只能是 admin 或 agent"));
            }

            if (request.Permissions is not null)
            {
                var validation = PermissionSet.ForRole(nextRole, request.Permissions);
                if (validation.IsFailure)
                {
                    return Result.Failure<UserSummary>(validation.Error);
                }
            }

            var roleChanged = role is not null && !string.Equals(role, aggregate.Role, StringComparison.Ordinal);
            var shouldChangePermissions = roleChanged || (request.Permissions is not null && nextRole != "admin");
            PermissionSet? permissions = null;
            IReadOnlyList<string>? storedPermissions = null;
            if (shouldChangePermissions)
            {
                var requestedPermissions = nextRole == "admin"
                    ? Array.Empty<string>()
                    : request.Permissions
                        ?? (aggregate.Role == "agent" ? aggregate.Permissions.Values : ["chat"]);
                var result = PermissionSet.ForRole(nextRole, requestedPermissions);
                if (result.IsFailure)
                {
                    return Result.Failure<UserSummary>(result.Error);
                }

                permissions = result.Value;
                storedPermissions = nextRole == "admin" ? Array.Empty<string>() : permissions.Values;
            }

            var nickname = request.Nickname?.Trim();
            var email = request.Email?.Trim();
            if (role is null && permissions is null && nickname is null && email is null
                && request.ReceiveAiConversations is null)
            {
                return Result.Success(ToSummary(aggregate));
            }

            var payload = new UserProfileUpdatedPayload(
                role,
                storedPermissions,
                nickname,
                email,
                request.ReceiveAiConversations);
            var nextUserVersion = checked(aggregate.UserVersion + 1);
            var protectedPayload = await eventRepository.ProtectPayloadAsync(
                    id,
                    UserProfileUpdatedEvent.EventName,
                    nextUserVersion,
                    JsonSerializer.SerializeToUtf8Bytes(payload),
                    cancellationToken)
                .ConfigureAwait(false);
            if (protectedPayload.IsFailure)
            {
                return Result.Failure<UserSummary>(protectedPayload.Error);
            }

            var update = aggregate.UpdateUser(
                role,
                permissions,
                nickname,
                email,
                request.ReceiveAiConversations,
                protectedPayload.Value,
                DateTimeOffset.UtcNow);
            if (update.IsFailure)
            {
                return Result.Failure<UserSummary>(update.Error);
            }

            var append = await eventRepository.AppendAsync(aggregate, snapshot.StreamVersion, cancellationToken)
                .ConfigureAwait(false);
            if (append.IsFailure)
            {
                if (IsAppendConflict(append.Error))
                {
                    continue;
                }

                return Result.Failure<UserSummary>(append.Error);
            }

            var projected = await eventRepository.WaitForProjectionAsync(aggregate.StreamVersion, cancellationToken)
                .ConfigureAwait(false);
            return projected.IsFailure
                ? Result.Failure<UserSummary>(projected.Error)
                : Result.Success(ToSummary(aggregate));
        }

        return ConcurrentModification<UserSummary>();
    }

    public Task<Result<AgentProfile>> GetProfileAsync(long id, CancellationToken cancellationToken = default) =>
        userQueries.GetProfileAsync(id, cancellationToken);

    public async Task<Result<AgentProfile>> UpdateProfileAsync(
        long id,
        UserProfileUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        var updated = await UpdateUserAsync(
                id,
                new UserUpdateRequest(
                    Nickname: request.Nickname,
                    Email: request.Email,
                    ReceiveAiConversations: request.ReceiveAiConversations),
                cancellationToken)
            .ConfigureAwait(false);
        if (updated.IsFailure)
        {
            return Result.Failure<AgentProfile>(updated.Error);
        }

        return await userQueries.GetProfileAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<long>> DeleteUserAsync(
        long id,
        long callerId,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
        {
            return NotFound<long>();
        }

        if (id == callerId)
        {
            return Result.Failure<long>(Error.Validation(
                "user.delete.self",
                "不能删除当前登录用户"));
        }

        for (var attempt = 0; attempt < MaximumAppendAttempts; attempt++)
        {
            var snapshotResult = await eventRepository.ReadWriteSnapshotAsync(
                    null,
                    id,
                    callerId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (snapshotResult.IsFailure)
            {
                if (IsStaleSnapshot(snapshotResult.Error))
                {
                    continue;
                }

                return Result.Failure<long>(snapshotResult.Error);
            }

            var snapshot = snapshotResult.Value;
            if (!string.Equals(snapshot.CallerRole, "admin", StringComparison.Ordinal))
            {
                return Result.Failure<long>(Error.Failure(
                    "user.delete.forbidden",
                    "只有管理员可以删除用户"));
            }

            if (!snapshot.UserVersion.HasValue)
            {
                return NotFound<long>();
            }

            if (string.Equals(snapshot.UserRole, "admin", StringComparison.Ordinal))
            {
                return Result.Failure<long>(Error.Validation(
                    "user.delete.admin",
                    "管理员账号不允许通过前端删除，请使用数据库维护"));
            }

            var load = await LoadAtSnapshotAsync(id, snapshot, cancellationToken).ConfigureAwait(false);
            if (load.IsFailure)
            {
                if (IsStaleSnapshot(load.Error))
                {
                    continue;
                }

                return Result.Failure<long>(load.Error);
            }

            var transfer = await ownershipTransfer.TransferAsync(id, callerId, cancellationToken)
                .ConfigureAwait(false);
            if (transfer.IsFailure)
            {
                return Result.Failure<long>(transfer.Error);
            }

            var erased = load.Value.Erase(DateTimeOffset.UtcNow);
            if (erased.IsFailure)
            {
                return Result.Failure<long>(erased.Error);
            }

            var append = await eventRepository.AppendAsync(load.Value, snapshot.StreamVersion, cancellationToken)
                .ConfigureAwait(false);
            if (append.IsFailure)
            {
                if (IsAppendConflict(append.Error))
                {
                    continue;
                }

                return Result.Failure<long>(append.Error);
            }

            var projected = await eventRepository.WaitForProjectionAsync(
                    load.Value.StreamVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            return projected.IsFailure
                ? Result.Failure<long>(projected.Error)
                : Result.Success(transfer.Value);
        }

        return Result.Failure<long>(Error.Failure(
            "user.delete.concurrent_modification",
            "The user could not be deleted because the identity stream kept changing."));
    }

    public async Task<Result> UpdatePasswordAsync(
        long userId,
        long callerId,
        string? oldPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var hash = HashPassword(newPassword);
        if (hash.IsFailure)
        {
            return Result.Failure(hash.Error);
        }

        for (var attempt = 0; attempt < MaximumAppendAttempts; attempt++)
        {
            var snapshotResult = await eventRepository.ReadWriteSnapshotAsync(
                    null,
                    userId,
                    callerId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (snapshotResult.IsFailure)
            {
                if (IsStaleSnapshot(snapshotResult.Error))
                {
                    continue;
                }

                return Result.Failure(snapshotResult.Error);
            }

            var snapshot = snapshotResult.Value;
            if (callerId != userId
                && !string.Equals(snapshot.CallerRole, "admin", StringComparison.Ordinal))
            {
                return Result.Failure(Error.Failure(
                    "user.password.forbidden",
                    "只有管理员可以修改其他用户密码"));
            }

            if (!snapshot.UserVersion.HasValue)
            {
                return Result.Failure(NotFoundError());
            }

            if (string.Equals(snapshot.UserRole, "admin", StringComparison.Ordinal))
            {
                return Result.Failure(Error.Validation(
                    "user.password.admin",
                    "管理员密码不允许通过前端修改，请使用数据库维护"));
            }

            var load = await LoadAtSnapshotAsync(userId, snapshot, cancellationToken).ConfigureAwait(false);
            if (load.IsFailure)
            {
                if (IsStaleSnapshot(load.Error))
                {
                    continue;
                }

                return Result.Failure(load.Error);
            }

            if (callerId == userId)
            {
                if (string.IsNullOrEmpty(oldPassword))
                {
                    return Result.Failure(Error.Validation(
                        "user.password.old_required",
                        "需要提供旧密码"));
                }

                if (!VerifyPassword(oldPassword, load.Value.PasswordHash))
                {
                    return Result.Failure(Error.Validation(
                        "user.password.old_invalid",
                        "旧密码不正确"));
                }
            }

            var nextUserVersion = checked(load.Value.UserVersion + 1);
            var protectedPayload = await eventRepository.ProtectPayloadAsync(
                    userId,
                    UserPasswordChangedEvent.EventName,
                    nextUserVersion,
                    JsonSerializer.SerializeToUtf8Bytes(new UserPasswordChangedPayload(hash.Value)),
                    cancellationToken)
                .ConfigureAwait(false);
            if (protectedPayload.IsFailure)
            {
                return Result.Failure(protectedPayload.Error);
            }

            var changed = load.Value.ChangePassword(hash.Value, protectedPayload.Value, DateTimeOffset.UtcNow);
            if (changed.IsFailure)
            {
                return Result.Failure(changed.Error);
            }

            var append = await eventRepository.AppendAsync(load.Value, snapshot.StreamVersion, cancellationToken)
                .ConfigureAwait(false);
            if (append.IsFailure)
            {
                if (IsAppendConflict(append.Error))
                {
                    continue;
                }

                return Result.Failure(append.Error);
            }

            return await eventRepository.WaitForProjectionAsync(load.Value.StreamVersion, cancellationToken)
                .ConfigureAwait(false);
        }

        return ConcurrentModification();
    }

    public async Task<Result<AuthenticatedUser>> AuthenticateAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return InvalidCredentials<AuthenticatedUser>();
        }

        var credential = await userQueries.FindCredentialsByUsernameAsync(username, cancellationToken)
            .ConfigureAwait(false);
        if (credential.IsFailure)
        {
            if (string.Equals(credential.Error.Code, "user.not_found", StringComparison.Ordinal))
            {
                return InvalidCredentials<AuthenticatedUser>();
            }

            return Result.Failure<AuthenticatedUser>(credential.Error);
        }

        if (!VerifyPassword(password, credential.Value.PasswordHash))
        {
            return InvalidCredentials<AuthenticatedUser>();
        }

        return Result.Success(new AuthenticatedUser(
            credential.Value.Id,
            credential.Value.Username,
            credential.Value.Role,
            credential.Value.Permissions));
    }

    private async Task<Result<UserAggregate>> LoadAtSnapshotAsync(
        long id,
        IdentityWriteSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var aggregate = await eventRepository.LoadAsync(id, cancellationToken).ConfigureAwait(false);
        if (aggregate.IsFailure)
        {
            return aggregate;
        }

        return aggregate.Value.StreamVersion == snapshot.StreamVersion
            && aggregate.Value.UserVersion == snapshot.UserVersion
            ? aggregate
            : Result.Failure<UserAggregate>(StaleSnapshotError());
    }

    private static UserSummary ToSummary(UserAggregate user) =>
        new(
            user.Id,
            user.Username,
            user.Role,
            user.Permissions.Values,
            user.AvatarUrl,
            user.Nickname,
            user.Email,
            user.ReceiveAiConversations,
            user.CreatedAt,
            user.UpdatedAt);

    private static bool IsStaleSnapshot(Error error) =>
        string.Equals(error.Code, "user.snapshot.stale", StringComparison.Ordinal);

    private static bool IsAppendConflict(Error error) =>
        string.Equals(error.Code, "user.event_store.conflict", StringComparison.Ordinal);

    private static Error StaleSnapshotError() =>
        Error.Failure("user.snapshot.stale", "The identity projection advanced during the command.");

    private static Error NotFoundError() =>
        Error.Failure("user.not_found", "用户不存在");

    private static Result<T> NotFound<T>() => Result.Failure<T>(NotFoundError());

    private static Result<T> UsernameExists<T>() =>
        Result.Failure<T>(Error.Validation("user.username_exists", "用户名已存在"));

    private static Result<T> InvalidCredentials<T>() =>
        Result.Failure<T>(Error.Failure("auth.invalid_credentials", "invalid username or password"));

    private static Result<T> ConcurrentModification<T>() =>
        Result.Failure<T>(Error.Failure(
            "user.concurrent_modification",
            "The identity stream kept changing; retry the command."));

    private static Result ConcurrentModification() =>
        Result.Failure(Error.Failure(
            "user.concurrent_modification",
            "The identity stream kept changing; retry the command."));
}
