namespace AiCs.Application.Conversations;

public sealed record LastMessageView(long Id, string Content, string MessageType, bool SenderIsAgent,
    bool IsRead, DateTimeOffset? ReadAt, DateTimeOffset CreatedAt);

public sealed record ConversationDetail(long Id, long VisitorId, long AgentId, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? LastSeenAt,
    string Website, string Referrer, string Browser, string Os, string Language, string IpAddress,
    string Location, string Email, string Phone, string Notes, long UnreadCount, LastMessageView? LastMessage);

public sealed record ConversationSummary(long Id, long VisitorId, long AgentId, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? LastSeenAt,
    string ConversationType, string ChatMode, long UnreadCount, bool HasParticipated, LastMessageView? LastMessage);

public sealed record ConversationPage(IReadOnlyList<ConversationSummary> Items, int Page, int PageSize,
    long Total, long TotalUnread, bool HasMore);

public sealed record MessageView(long Id, long ConversationId, long SenderId, bool SenderIsAgent,
    string Content, string MessageType, string ChatMode, bool IsRead, DateTimeOffset? ReadAt,
    DateTimeOffset CreatedAt, string? FileUrl, string? FileType, string? FileName, long? FileSize,
    string? MimeType, string SourcesUsed, bool IsAiGenerationFailed);

public sealed record MessagesReadView(long ConversationId, IReadOnlyList<long> MessageIds,
    int Updated, long UnreadCount, DateTimeOffset? ReadAt);
