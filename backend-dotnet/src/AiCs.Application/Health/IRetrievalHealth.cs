using Compendium.Core.Results;

namespace AiCs.Application.Health;

public interface IRetrievalHealth
{
    Task<Result> CheckAsync(CancellationToken cancellationToken);

    IReadOnlyDictionary<string, double> GetMetrics();
}
