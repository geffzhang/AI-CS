using AiCs.Domain.Users.Events;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;

namespace AiCs.Domain.Users;

public sealed class UserAggregate
{
    public const string IdentityStreamId = "identity";
    public const string AggregateType = "user";

    private readonly List<DomainEventBase> _pendingEvents = [];

    private UserAggregate(
        long id,
        string username,
        string passwordHash,
        string role,
        PermissionSet permissions,
        string avatarUrl,
        string nickname,
        string email,
        bool receiveAiConversations,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        long userVersion,
        long streamVersion,
        bool isDeleted)
    {
        Id = id;
        Username = username;
        PasswordHash = passwordHash;
        Role = role;
        Permissions = permissions;
        AvatarUrl = avatarUrl;
        Nickname = nickname;
        Email = email;
        ReceiveAiConversations = receiveAiConversations;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
        UserVersion = userVersion;
        StreamVersion = streamVersion;
        IsDeleted = isDeleted;
    }

    public long Id { get; }

    public string Username { get; private set; }

    public string PasswordHash { get; private set; }

    public string Role { get; private set; }

    public PermissionSet Permissions { get; private set; }

    public string AvatarUrl { get; private set; }

    public string Nickname { get; private set; }

    public string Email { get; private set; }

    public bool ReceiveAiConversations { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public long UserVersion { get; private set; }

    public long StreamVersion { get; private set; }

    public bool IsDeleted { get; private set; }

    public IReadOnlyList<DomainEventBase> PendingEvents => _pendingEvents;

    public static Result<UserAggregate> Create(
        long id,
        string username,
        string passwordHash,
        string role,
        IEnumerable<string>? permissions,
        string avatarUrl,
        string nickname,
        string email,
        bool receiveAiConversations,
        DateTimeOffset occurredOn,
        ProtectedPayload protectedPayload,
        long streamVersion = 0)
    {
        if (id <= 0 || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(passwordHash))
        {
            return Result.Failure<UserAggregate>(Error.Validation(
                "user.create.required",
                "A positive ID, username, and password hash are required."));
        }

        var permissionSet = PermissionSet.ForRole(role, permissions);
        if (permissionSet.IsFailure)
        {
            return Result.Failure<UserAggregate>(permissionSet.Error);
        }

        if (protectedPayload is null)
        {
            return Result.Failure<UserAggregate>(Error.Validation(
                "user.create.payload_required",
                "A protected user payload is required."));
        }

        var user = new UserAggregate(
            id,
            username,
            passwordHash,
            role,
            permissionSet.Value,
            avatarUrl,
            nickname,
            email,
            receiveAiConversations,
            occurredOn,
            occurredOn,
            1,
            streamVersion,
            false);
        user.AddEvent(new UserCreatedEvent(
            id,
            1,
            checked(streamVersion + 1),
            occurredOn,
            protectedPayload));
        return Result.Success(user);
    }

    public static Result<UserAggregate> Restore(
        long id,
        string username,
        string passwordHash,
        string role,
        IEnumerable<string>? permissions,
        string avatarUrl,
        string nickname,
        string email,
        bool receiveAiConversations,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        long userVersion,
        long streamVersion,
        bool isDeleted)
    {
        if (id <= 0
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(passwordHash)
            || userVersion < 1
            || streamVersion < 1)
        {
            return Result.Failure<UserAggregate>(Error.Validation(
                "user.restore.invalid_state",
                "The user state is incomplete or invalid."));
        }

        var permissionSet = PermissionSet.ForRole(role, permissions);
        if (permissionSet.IsFailure)
        {
            return Result.Failure<UserAggregate>(permissionSet.Error);
        }

        return Result.Success(new UserAggregate(
            id,
            username,
            passwordHash,
            role,
            permissionSet.Value,
            avatarUrl,
            nickname,
            email,
            receiveAiConversations,
            createdAt,
            updatedAt,
            userVersion,
            streamVersion,
            isDeleted));
    }

    public Result RestoreProfile(
        string? role,
        IEnumerable<string>? permissions,
        string? nickname,
        string? email,
        bool? receiveAiConversations,
        DateTimeOffset occurredOn,
        long userVersion,
        long streamVersion)
    {
        if (IsDeleted || userVersion != UserVersion + 1 || streamVersion <= StreamVersion)
        {
            return InvalidHistory();
        }

        var nextRole = role ?? Role;
        var permissionValues = permissions
            ?? (string.Equals(nextRole, Role, StringComparison.Ordinal) ? Permissions.Values : null);
        var permissionResult = PermissionSet.ForRole(nextRole, permissionValues);
        if (permissionResult.IsFailure)
        {
            return Result.Failure(permissionResult.Error);
        }

        Role = nextRole;
        Permissions = permissionResult.Value;
        if (nickname is not null)
        {
            Nickname = nickname;
        }

        if (email is not null)
        {
            Email = email;
        }

        if (receiveAiConversations.HasValue)
        {
            ReceiveAiConversations = receiveAiConversations.Value;
        }

        UpdatedAt = occurredOn;
        UserVersion = userVersion;
        StreamVersion = streamVersion;
        return Result.Success();
    }

    public Result RestorePassword(
        string passwordHash,
        DateTimeOffset occurredOn,
        long userVersion,
        long streamVersion)
    {
        if (IsDeleted
            || string.IsNullOrWhiteSpace(passwordHash)
            || userVersion != UserVersion + 1
            || streamVersion <= StreamVersion)
        {
            return InvalidHistory();
        }

        PasswordHash = passwordHash;
        UpdatedAt = occurredOn;
        UserVersion = userVersion;
        StreamVersion = streamVersion;
        return Result.Success();
    }

    public Result RestoreErasure(long userVersion, long streamVersion, DateTimeOffset occurredOn)
    {
        if (IsDeleted || userVersion != UserVersion + 1 || streamVersion <= StreamVersion)
        {
            return InvalidHistory();
        }

        IsDeleted = true;
        UpdatedAt = occurredOn;
        UserVersion = userVersion;
        StreamVersion = streamVersion;
        return Result.Success();
    }

    public void AdvanceStreamVersion(long streamVersion)
    {
        if (streamVersion < StreamVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(streamVersion));
        }

        StreamVersion = streamVersion;
    }

    public Result<IReadOnlyList<DomainEventBase>> UpdateProfile(
        string? nickname,
        string? email,
        bool? receiveAiConversations,
        ProtectedPayload protectedPayload,
        DateTimeOffset occurredOn) =>
        UpdateUser(
            role: null,
            permissions: null,
            nickname,
            email,
            receiveAiConversations,
            protectedPayload,
            occurredOn);

    public Result<IReadOnlyList<DomainEventBase>> UpdateUser(
        string? role,
        PermissionSet? permissions,
        string? nickname,
        string? email,
        bool? receiveAiConversations,
        ProtectedPayload protectedPayload,
        DateTimeOffset occurredOn)
    {
        if (IsDeleted)
        {
            return DeletedFailure<IReadOnlyList<DomainEventBase>>();
        }

        if (role is not null && role is not ("admin" or "agent"))
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "user.role.invalid",
                "Role must be admin or agent."));
        }

        if (role is null
            && permissions is null
            && nickname is null
            && email is null
            && receiveAiConversations is null)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        if (protectedPayload is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "user.profile.payload_required",
                "A protected profile payload is required."));
        }

        var nextRole = role ?? Role;
        var roleChanged = !string.Equals(nextRole, Role, StringComparison.Ordinal);
        var permissionValues = permissions?.Values
            ?? (roleChanged ? null : Permissions.Values);
        var permissionResult = PermissionSet.ForRole(nextRole, permissionValues);
        if (permissionResult.IsFailure)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(permissionResult.Error);
        }

        Role = nextRole;
        Permissions = permissionResult.Value;

        if (nickname is not null)
        {
            Nickname = nickname;
        }

        if (email is not null)
        {
            Email = email;
        }

        if (receiveAiConversations.HasValue)
        {
            ReceiveAiConversations = receiveAiConversations.Value;
        }

        UpdatedAt = occurredOn;
        AddEvent(new UserProfileUpdatedEvent(
            Id,
            checked(UserVersion + 1),
            checked(StreamVersion + 1),
            occurredOn,
            protectedPayload));
        return Result.Success<IReadOnlyList<DomainEventBase>>([_pendingEvents[^1]]);
    }

    public Result<IReadOnlyList<DomainEventBase>> ChangePassword(
        string passwordHash,
        ProtectedPayload protectedPayload,
        DateTimeOffset occurredOn)
    {
        if (IsDeleted)
        {
            return DeletedFailure<IReadOnlyList<DomainEventBase>>();
        }

        if (string.IsNullOrWhiteSpace(passwordHash))
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "user.password.required",
                "A password hash is required."));
        }

        if (protectedPayload is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "user.password.payload_required",
                "A protected password payload is required."));
        }

        PasswordHash = passwordHash;
        UpdatedAt = occurredOn;
        AddEvent(new UserPasswordChangedEvent(
            Id,
            checked(UserVersion + 1),
            checked(StreamVersion + 1),
            occurredOn,
            protectedPayload));
        return Result.Success<IReadOnlyList<DomainEventBase>>([_pendingEvents[^1]]);
    }

    public Result<IReadOnlyList<DomainEventBase>> Erase(DateTimeOffset occurredOn)
    {
        if (IsDeleted)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        UpdatedAt = occurredOn;
        IsDeleted = true;
        AddEvent(new UserErasedEvent(
            Id,
            checked(UserVersion + 1),
            checked(StreamVersion + 1),
            occurredOn));
        return Result.Success<IReadOnlyList<DomainEventBase>>([_pendingEvents[^1]]);
    }

    private void AddEvent(DomainEventBase domainEvent)
    {
        _pendingEvents.Add(domainEvent);
        UserVersion = domainEvent is UserErasedEvent erased
            ? erased.UserVersion
            : domainEvent switch
            {
                UserCreatedEvent created => created.UserVersion,
                UserProfileUpdatedEvent updated => updated.UserVersion,
                UserPasswordChangedEvent passwordChanged => passwordChanged.UserVersion,
                _ => UserVersion
            };
        StreamVersion = domainEvent.AggregateVersion;
    }

    private static Result<T> DeletedFailure<T>() =>
        Result.Failure<T>(Error.Failure("user.deleted", "The user has been erased."));

    private static Result InvalidHistory() =>
        Result.Failure(Error.Failure(
            "user.history.invalid",
            "The user event history is inconsistent."));
}
