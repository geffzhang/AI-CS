using AiCs.Domain.Users.Events;

namespace AiCs.Domain.Conversations.Events;

// Serialize and encrypt these payload shapes before attaching them to domain events.
public sealed record ConversationCreatedPayload(
    long VisitorId,
    string? AccessToken,
    string? Website,
    string? Referrer,
    string? Browser,
    string? OperatingSystem,
    string? Language,
    string? IpAddress,
    string? Location,
    long? AiConfigId);

public sealed record ConversationMetadataUpdatedPayload(
    string? Website,
    string? Referrer,
    string? Browser,
    string? OperatingSystem,
    string? Language,
    string? IpAddress,
    string? Location);

public sealed record ConversationContactUpdatedPayload(string? Email, string? Phone, string? Notes);

public sealed record MessageCreatedPayload(
    long MessageId,
    string Content,
    string? FileUrl,
    string? FileType,
    string? FileName,
    long? FileSize,
    string? MimeType,
    string? SourcesUsed = null,
    bool IsAiGenerationFailed = false,
    long? ReplyToMessageId = null);

public sealed record ConversationInitialMessage(
    Guid EventId,
    string MessageType,
    ProtectedPayload ProtectedPayload);
