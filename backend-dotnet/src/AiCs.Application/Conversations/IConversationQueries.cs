using Compendium.Core.Results;

namespace AiCs.Application.Conversations;

public interface IConversationQueries
{
    Task<Result<ConversationDetail>> DetailAsync(long id, CancellationToken cancellationToken = default);
    Task<Result<ConversationDetail?>> FindOpenAsync(long visitorId, CancellationToken cancellationToken = default);
    Task<Result<bool>> ValidateTokenAsync(long id, string token, CancellationToken cancellationToken = default);
    Task<Result<ConversationPage>> ListAsync(long agentId, string status = "open", int page = 1,
        int pageSize = 50, CancellationToken cancellationToken = default);
    Task<Result<IReadOnlyList<ConversationSummary>>> SearchAsync(string query, long agentId,
        string status = "open", CancellationToken cancellationToken = default);
    Task<Result<IReadOnlyList<MessageView>>> MessagesAsync(long id, bool includeAiMessages = false,
        CancellationToken cancellationToken = default);
    Task<Result<MessageView>> MessageAsync(long id, long messageId, CancellationToken cancellationToken = default);
    Task<Result<IReadOnlyList<long>>> UnreadIdsAsync(long id, bool readerIsAgent,
        CancellationToken cancellationToken = default);
    Task<Result<MessagesReadView>> ReadResultAsync(long id, bool readerIsAgent,
        IReadOnlyList<long> messageIds, DateTimeOffset? readAt, CancellationToken cancellationToken = default);
}
