using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Application.Users;

public interface IUserEventRepository
{
    Task<Result<UserAggregate>> LoadAsync(long id, CancellationToken cancellationToken);

    Task<Result> AppendAsync(
        UserAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken);

    Task<Result<IdentityWriteSnapshot>> ReadWriteSnapshotAsync(
        string? username,
        long? userId,
        long? callerId,
        CancellationToken cancellationToken);

    Task<Result<ProtectedPayload>> CreateProtectedPayloadAsync(
        long userId,
        string eventType,
        long userVersion,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken);

    Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long userId,
        string eventType,
        long userVersion,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken);

    Task<Result> CleanupUncommittedDataKeyAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<Result> WaitForProjectionAsync(
        long streamVersion,
        CancellationToken cancellationToken);
}
