using Compendium.Core.Results;

namespace AiCs.Application.Users;

public interface IUserIdGenerator
{
    Task<Result<long>> NextAsync(CancellationToken cancellationToken);
}
