using AiCs.Application.AiConfigurations;
using AiCs.Application.Users;
using AiCs.Domain.AiConfigurations;
using Compendium.Core.Results;

namespace AiCs.Infrastructure.Persistence;

public sealed class AiConfigurationOwnershipTransfer(
    TimeProvider clock,
    IAiConfigurationQueries queries,
    IAiConfigurationEventRepository repository) : IAgentConfigurationOwnershipTransfer
{
    public async Task<Result<long>> TransferAsync(
        long deletedUserId,
        long administratorId,
        CancellationToken cancellationToken)
    {
        if (deletedUserId <= 0 || administratorId <= 0)
        {
            return Result.Failure<long>(Error.Validation(
                "ai_configuration.transfer.invalid_owner",
                "Positive user IDs are required for ownership transfer."));
        }

        var configurations = await queries.ListAsync(deletedUserId, cancellationToken).ConfigureAwait(false);
        if (configurations.IsFailure)
        {
            return Result.Failure<long>(configurations.Error);
        }

        long transferredCount = 0;
        foreach (var configuration in configurations.Value)
        {
            var loaded = await repository.LoadAsync(configuration.Id, cancellationToken).ConfigureAwait(false);
            if (loaded.IsFailure)
            {
                return Result.Failure<long>(loaded.Error);
            }

            var aggregate = loaded.Value.Aggregate;
            if (aggregate.IsDeleted || aggregate.OwnerUserId != deletedUserId)
            {
                continue;
            }

            var expectedVersion = aggregate.AggregateVersion;
            var transferred = aggregate.TransferOwnership(
                administratorId,
                Guid.NewGuid(),
                clock.GetUtcNow());
            if (transferred.IsFailure)
            {
                return Result.Failure<long>(transferred.Error);
            }

            if (transferred.Value.Count == 0)
            {
                continue;
            }

            var append = await repository.AppendAsync(aggregate, expectedVersion, cancellationToken)
                .ConfigureAwait(false);
            if (append.IsFailure)
            {
                return Result.Failure<long>(append.Error);
            }

            var projection = await repository.WaitForProjectionAsync(
                    AiConfigurationAggregate.StreamId(configuration.Id),
                    aggregate.AggregateVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            if (projection.IsFailure)
            {
                return Result.Failure<long>(projection.Error);
            }

            transferredCount++;
        }

        return Result.Success(transferredCount);
    }
}
