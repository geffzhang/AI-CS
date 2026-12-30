using Compendium.Core.Results;

namespace AiCs.Application.Conversations;

public interface IConversationIdGenerator
{
    Task<Result<long>> NextConversationIdAsync(CancellationToken cancellationToken);

    Task<Result<long>> NextMessageIdAsync(CancellationToken cancellationToken);
}
