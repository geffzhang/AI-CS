using Compendium.Core.Results;

namespace AiCs.Application.Users;

public interface IAgentConfigurationOwnershipTransfer
{
    Task<Result<long>> TransferAsync(
        long deletedUserId,
        long administratorId,
        CancellationToken cancellationToken);
}
