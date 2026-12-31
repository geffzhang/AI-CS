namespace AiCs.Application.Conversations;

public enum RealtimeAudience
{
    Conversation,
    AllAgents
}

public sealed record ConversationRealtimeEvent(string Type, long ConversationId, object Data);

public sealed record MessagesReadRealtimeData(
    long ConversationId,
    IReadOnlyList<long> MessageIds,
    bool ReaderIsAgent,
    DateTimeOffset? ReadAt,
    long UnreadCount);
