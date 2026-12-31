using AiCs.Domain.Conversations;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Application.Conversations;

public interface IConversationEventRepository
{
    Task<Result<ConversationAggregate>> LoadAsync(
        long conversationId,
        CancellationToken cancellationToken);

    Task<Result<bool>> HasAiReplyAsync(
        long conversationId,
        long sourceMessageId,
        CancellationToken cancellationToken);

    Task<Result> AppendAsync(
        ConversationAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken);

    Task<Result<string>> ReadVisitorAccessTokenAsync(
        long conversationId,
        CancellationToken cancellationToken);

    Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long conversationId,
        Guid eventId,
        long aggregateVersion,
        string eventType,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken);

    Task<Result> WaitForProjectionAsync(
        string streamId,
        long version,
        CancellationToken cancellationToken);
}
