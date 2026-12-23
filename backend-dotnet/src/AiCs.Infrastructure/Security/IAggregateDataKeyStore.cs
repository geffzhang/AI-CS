using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Security;

public interface IAggregateDataKeyStore
{
    Task<Result<byte[]>> CreateAsync(
        string aggregateType,
        string aggregateId,
        CancellationToken cancellationToken);

    Task<Result<byte[]>> GetAsync(
        string aggregateType,
        string aggregateId,
        CancellationToken cancellationToken);

    Task<Result> DestroyAsync(
        string aggregateType,
        string aggregateId,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken);
}
