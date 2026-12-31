namespace AiCs.Domain.Conversations;

public sealed record ConversationState(
    long ConversationId,
    string Status,
    string ChatMode,
    long? AgentId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long AggregateVersion,
    long? AiConfigId = null);

public enum ConversationContactField
{
    Email,
    Phone,
    Notes
}

public enum ConversationMetadataField
{
    Website,
    Referrer,
    Browser,
    OperatingSystem,
    Language,
    IpAddress,
    Location,
    LastSeenAt
}
