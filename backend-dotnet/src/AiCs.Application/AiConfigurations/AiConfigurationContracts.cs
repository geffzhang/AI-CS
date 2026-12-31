using AiCs.Domain.AiConfigurations;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Application.AiConfigurations;

public sealed record AiConfigurationView(
    long Id,
    long UserId,
    string Provider,
    string ApiUrl,
    string Model,
    string ModelType,
    string Protocol,
    bool IsActive,
    bool IsPublic,
    string Description,
    string CreatedAt,
    string UpdatedAt);

public sealed record AiConfigurationWrite(
    string? Provider,
    string? ApiUrl,
    string? ApiKey,
    string? Model,
    string? ModelType,
    bool? IsActive,
    bool? IsPublic,
    string? Description);

public sealed record AiConfigurationSnapshot(
    AiConfigurationAggregate Aggregate,
    AiConfigurationPayload Payload);

public interface IAiConfigurationQueries
{
    Task<Result<AiConfigurationView?>> FindByIdAsync(
        long id,
        CancellationToken cancellationToken);

    Task<Result<AiConfigurationView?>> FindAsync(
        long userId,
        long id,
        CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<AiConfigurationView>>> ListAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<AiConfigurationView>>> ListPublicAsync(
        string modelType,
        CancellationToken cancellationToken);
}

public interface IAiConfigurationCommandService
{
    Task<Result<AiConfigurationView>> CreateAsync(
        long actorUserId,
        long userId,
        AiConfigurationWrite request,
        CancellationToken cancellationToken);

    Task<Result<AiConfigurationView>> UpdateAsync(
        long actorUserId,
        long userId,
        long id,
        AiConfigurationWrite request,
        CancellationToken cancellationToken);

    Task<Result> DeleteAsync(
        long actorUserId,
        long userId,
        long id,
        CancellationToken cancellationToken);
}

public interface IAiConfigurationEventRepository
{
    Task<Result<long>> NextIdAsync(CancellationToken cancellationToken);

    Task<Result<AiConfigurationSnapshot>> LoadAsync(long id, CancellationToken cancellationToken);

    Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long id,
        Guid eventId,
        long aggregateVersion,
        string eventType,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken);

    Task<Result> AppendAsync(
        AiConfigurationAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken);

    Task<Result> WaitForProjectionAsync(
        string streamId,
        long version,
        CancellationToken cancellationToken);
}
