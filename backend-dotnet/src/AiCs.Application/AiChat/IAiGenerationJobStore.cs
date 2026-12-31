using Compendium.Core.Results;

namespace AiCs.Application.AiChat;

public sealed record AiGenerationJob(
    long SourceMessageId,
    long ConversationId,
    long AiConfigurationId,
    int AttemptCount,
    DateTimeOffset? LeaseExpiresAt);

public interface IAiGenerationJobStore
{
    Task<Result<AiGenerationJob?>> ClaimNextAsync(
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);
}
