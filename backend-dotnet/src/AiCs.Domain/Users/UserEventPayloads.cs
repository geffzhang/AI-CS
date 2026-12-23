namespace AiCs.Domain.Users;

public sealed record UserCreatedPayload(
    string Username,
    string PasswordHash,
    string Role,
    IReadOnlyList<string> Permissions,
    string AvatarUrl,
    string Nickname,
    string Email,
    bool ReceiveAiConversations);

public sealed record UserProfileUpdatedPayload(
    string? Role,
    IReadOnlyList<string>? Permissions,
    string? Nickname,
    string? Email,
    bool? ReceiveAiConversations);

public sealed record UserPasswordChangedPayload(string PasswordHash);
