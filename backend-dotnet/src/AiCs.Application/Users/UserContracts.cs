namespace AiCs.Application.Users;

public sealed record UserSummary(
    long Id,
    string Username,
    string Role,
    IReadOnlyList<string> Permissions,
    string AvatarUrl,
    string Nickname,
    string Email,
    bool ReceiveAiConversations,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AgentProfile(
    long Id,
    string Username,
    string Role,
    IReadOnlyList<string> Permissions,
    string AvatarUrl,
    string Nickname,
    string Email,
    bool ReceiveAiConversations);

public sealed record AuthenticatedUser(long Id, string Username, string Role, IReadOnlyList<string> Permissions);

public sealed record UserCredential(
    long Id,
    string Username,
    string Role,
    string PasswordHash,
    IReadOnlyList<string> Permissions);

public sealed record UserUpdateRequest(
    string? Role = null,
    IReadOnlyList<string>? Permissions = null,
    string? Nickname = null,
    string? Email = null,
    bool? ReceiveAiConversations = null);

public sealed record UserProfileUpdateRequest(
    string? Nickname = null,
    string? Email = null,
    bool? ReceiveAiConversations = null);

public sealed record IdentityWriteSnapshot(
    long StreamVersion,
    long ProjectionVersion,
    bool UsernameExists,
    long? UserVersion,
    string? UserRole,
    string? CallerRole);
