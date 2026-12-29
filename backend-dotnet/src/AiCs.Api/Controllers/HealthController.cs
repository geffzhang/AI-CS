using AiCs.Application.Health;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class HealthController(
    IRetrievalHealth retrievalHealth,
    ILogger<HealthController> logger) : ControllerBase
{
    [HttpGet("health")]
    public async Task<IActionResult> Check(CancellationToken cancellationToken)
    {
        try
        {
            var result = await retrievalHealth.CheckAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { status = "unhealthy", error = result.Error.Message });
            }

            return Ok(new { status = "healthy", error = string.Empty });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Retrieval health check failed unexpectedly.");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { status = "unhealthy", error = exception.Message });
        }
    }

    [HttpGet("health/metrics")]
    public IActionResult Metrics()
    {
        try
        {
            var metrics = retrievalHealth.GetMetrics();
            var response = new RetrievalMetrics(
                IntegerMetric(metrics, "total_queries"),
                IntegerMetric(metrics, "successful_queries"),
                IntegerMetric(metrics, "failed_queries"),
                DecimalMetric(metrics, "success_rate"),
                IntegerMetric(metrics, "cache_hits"),
                IntegerMetric(metrics, "cache_misses"),
                DecimalMetric(metrics, "cache_hit_rate"),
                IntegerMetric(metrics, "average_latency_ms"),
                IntegerMetric(metrics, "min_latency_ms"),
                IntegerMetric(metrics, "max_latency_ms"));
            return Ok(response);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Retrieval metrics lookup failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "获取性能指标失败");
        }
    }

    private static long IntegerMetric(IReadOnlyDictionary<string, double> metrics, string name)
    {
        if (!metrics.TryGetValue(name, out var value)
            || !double.IsFinite(value)
            || value < 0
            || value > long.MaxValue
            || value != Math.Truncate(value))
        {
            throw new InvalidOperationException("Retrieval metric is missing or invalid.");
        }

        return checked((long)value);
    }

    private static double DecimalMetric(IReadOnlyDictionary<string, double> metrics, string name)
    {
        if (!metrics.TryGetValue(name, out var value) || !double.IsFinite(value))
        {
            throw new InvalidOperationException("Retrieval metric is missing or invalid.");
        }

        return value;
    }

    private sealed record RetrievalMetrics(
        long TotalQueries,
        long SuccessfulQueries,
        long FailedQueries,
        double SuccessRate,
        long CacheHits,
        long CacheMisses,
        double CacheHitRate,
        long AverageLatencyMs,
        long MinLatencyMs,
        long MaxLatencyMs);
}
