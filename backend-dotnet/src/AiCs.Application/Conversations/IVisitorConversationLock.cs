namespace AiCs.Application.Conversations;

public interface IVisitorConversationLock
{
    Task<IAsyncDisposable> AcquireAsync(long visitorId, CancellationToken cancellationToken);
}
