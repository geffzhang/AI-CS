using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Infrastructure.Security;

public interface IEventPayloadProtector
{
    ProtectedPayload Protect(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> dataKey);

    Result<byte[]> Unprotect(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion,
        ProtectedPayload payload,
        ReadOnlySpan<byte> dataKey);
}
