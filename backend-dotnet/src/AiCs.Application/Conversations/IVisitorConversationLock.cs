namespace AiCs.Application.Conversations;

public interface IVisitorConversationLock
{
    Task<IVisitorConversationLease> AcquireAsync(long visitorId, CancellationToken cancellationToken);
}

public interface IVisitorConversationLease : IAsyncDisposable
{
    Task TrackCreationAsync(long conversationId, CancellationToken cancellationToken);
    Task ConfirmCreationAsync(CancellationToken cancellationToken);
}
