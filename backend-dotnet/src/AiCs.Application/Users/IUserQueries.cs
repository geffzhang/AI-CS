using Compendium.Core.Results;

namespace AiCs.Application.Users;

public interface IUserQueries
{
    Task<Result<IReadOnlyList<UserSummary>>> ListAsync(CancellationToken cancellationToken);

    Task<Result<UserSummary>> GetByIdAsync(long id, CancellationToken cancellationToken);

    Task<Result<AgentProfile>> GetProfileAsync(long id, CancellationToken cancellationToken);

    Task<Result<UserCredential>> FindCredentialsByUsernameAsync(
        string username,
        CancellationToken cancellationToken);

    Task<Result<AuthenticatedUser>> FindAuthenticatedUserByIdAsync(
        long id,
        CancellationToken cancellationToken);
}
