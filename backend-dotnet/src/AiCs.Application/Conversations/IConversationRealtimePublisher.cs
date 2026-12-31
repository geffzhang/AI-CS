namespace AiCs.Application.Conversations;

/// <summary>Publishes best-effort realtime events without changing committed command outcomes.</summary>
public interface IConversationRealtimePublisher
{
    Task PublishAsync(
        ConversationRealtimeEvent message,
        RealtimeAudience audience,
        CancellationToken cancellationToken);
}
