using AiCs.Application.Health;
using Compendium.Core.Results;

namespace AiCs.Api.DifferentialTestHost;

public sealed class DeterministicRetrievalHealth : IRetrievalHealth
{
    private const string ProviderError =
        "OpenAI API 返回错误状态码 503: {\"error\":\"fixture unavailable\"}";

    private static readonly IReadOnlyDictionary<string, double> Metrics =
        new Dictionary<string, double>
        {
            ["total_queries"] = 0,
            ["successful_queries"] = 0,
            ["failed_queries"] = 0,
            ["success_rate"] = 0,
            ["cache_hits"] = 0,
            ["cache_misses"] = 0,
            ["cache_hit_rate"] = 0,
            ["average_latency_ms"] = 0,
            ["min_latency_ms"] = 3_600_000,
            ["max_latency_ms"] = 0
        };

    private int _checks;

    public Task<Result> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var check = Interlocked.Increment(ref _checks);
        if (check > 4)
        {
            throw new InvalidOperationException("Unexpected differential health check.");
        }

        var result = check % 2 == 1
            ? Result.Success()
            : Result.Failure(Error.Failure("embedding.unavailable", ProviderError));
        return Task.FromResult(result);
    }

    public IReadOnlyDictionary<string, double> GetMetrics() => Metrics;
}
