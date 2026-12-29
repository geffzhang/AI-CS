using System.Net;
using System.Text.Json;
using AiCs.Api.Controllers;
using AiCs.Api.Serialization;
using AiCs.Application.Health;
using Compendium.Core.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

public sealed class RetrievalHealthContractTests
{
    [Fact]
    public async Task HealthRoutesAreNotMappedWithoutRetrievalService()
    {
        await using var app = await CreateHostAsync();
        using var client = app.GetTestClient();

        using var rootResponse = await client.GetAsync("/health");
        using var apiResponse = await client.GetAsync("/api/health");
        using var rootMetrics = await client.GetAsync("/health/metrics");
        using var apiMetrics = await client.GetAsync("/api/health/metrics");

        Assert.Equal(HttpStatusCode.NotFound, rootResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, apiResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, rootMetrics.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, apiMetrics.StatusCode);
    }

    [Theory]
    [InlineData(false, true, true, "embedding service unavailable")]
    [InlineData(true, true, false, "vector search unavailable")]
    public async Task HealthFailureReturnsGoCompatibleUnavailableResponse(
        bool embeddingSucceeds,
        bool vectorAvailable,
        bool vectorSearchSucceeds,
        string expectedError)
    {
        var retrievalHealth = new ControlledRetrievalHealth(
            embeddingSucceeds,
            vectorAvailable,
            vectorSearchSucceeds,
            ZeroMetrics());
        await using var app = await CreateHostAsync(retrievalHealth);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/health");
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("unhealthy", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(expectedError, body.RootElement.GetProperty("error").GetString());
        Assert.Equal("health check", retrievalHealth.EmbeddedText);
    }

    [Fact]
    public async Task HealthyEmbeddingSkipsDisabledVectorStore()
    {
        var retrievalHealth = new ControlledRetrievalHealth(
            embeddingSucceeds: true,
            vectorAvailable: false,
            vectorSearchSucceeds: true,
            ZeroMetrics());
        await using var app = await CreateHostAsync(retrievalHealth);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/health");
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("healthy", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(string.Empty, body.RootElement.GetProperty("error").GetString());
        Assert.False(retrievalHealth.VectorSearchPerformed);
    }

    [Fact]
    public async Task HealthyEmbeddingChecksAnAvailableVectorStore()
    {
        var retrievalHealth = new ControlledRetrievalHealth(
            embeddingSucceeds: true,
            vectorAvailable: true,
            vectorSearchSucceeds: true,
            ZeroMetrics());
        await using var app = await CreateHostAsync(retrievalHealth);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(retrievalHealth.VectorSearchPerformed);
    }

    [Fact]
    public async Task ThrownHealthCheckFailureReturnsGoCompatibleUnavailableResponse()
    {
        const string errorMessage = "embedding transport failed";
        await using var app = await CreateHostAsync(new ThrowingRetrievalHealth(errorMessage));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/health");
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("unhealthy", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(errorMessage, body.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetricsReturnTheCompleteRetrievalSnapshot(bool nonEmpty)
    {
        var metrics = nonEmpty
            ? new Dictionary<string, double>
            {
                ["total_queries"] = 4,
                ["successful_queries"] = 3,
                ["failed_queries"] = 1,
                ["success_rate"] = 75,
                ["cache_hits"] = 2,
                ["cache_misses"] = 1,
                ["cache_hit_rate"] = 200d / 3,
                ["average_latency_ms"] = 12,
                ["min_latency_ms"] = 3,
                ["max_latency_ms"] = 45
            }
            : ZeroMetrics();
        var retrievalHealth = new ControlledRetrievalHealth(true, false, true, metrics);
        await using var app = await CreateHostAsync(retrievalHealth);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/health/metrics");
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(10, body.RootElement.EnumerateObject().Count());
        Assert.Equal(nonEmpty ? 4 : 0, body.RootElement.GetProperty("total_queries").GetInt64());
        Assert.Equal(nonEmpty ? 3 : 0, body.RootElement.GetProperty("successful_queries").GetInt64());
        Assert.Equal(nonEmpty ? 1 : 0, body.RootElement.GetProperty("failed_queries").GetInt64());
        Assert.Equal(nonEmpty ? 75 : 0, body.RootElement.GetProperty("success_rate").GetDouble());
        Assert.Equal(nonEmpty ? 2 : 0, body.RootElement.GetProperty("cache_hits").GetInt64());
        Assert.Equal(nonEmpty ? 1 : 0, body.RootElement.GetProperty("cache_misses").GetInt64());
        Assert.Equal(
            nonEmpty ? 200d / 3 : 0,
            body.RootElement.GetProperty("cache_hit_rate").GetDouble(),
            5);
        Assert.Equal(nonEmpty ? 12 : 0, body.RootElement.GetProperty("average_latency_ms").GetInt64());
        Assert.Equal(nonEmpty ? 3 : 3_600_000, body.RootElement.GetProperty("min_latency_ms").GetInt64());
        Assert.Equal(nonEmpty ? 45 : 0, body.RootElement.GetProperty("max_latency_ms").GetInt64());
    }

    private static Dictionary<string, double> ZeroMetrics() => new()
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

    private static async Task<WebApplication> CreateHostAsync(IRetrievalHealth? retrievalHealth = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        if (retrievalHealth is not null)
        {
            builder.Services.AddSingleton<IRetrievalHealth>(retrievalHealth);
        }

        builder.Services.AddControllers(options =>
            {
                options.Conventions.Add(new RetrievalHealthControllerConvention(builder.Services));
            })
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
                options.JsonSerializerOptions.Converters.Add(new GoTimestampJsonConverter());
            })
            .AddApplicationPart(typeof(HealthController).Assembly);
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private sealed class ControlledRetrievalHealth(
        bool embeddingSucceeds,
        bool vectorAvailable,
        bool vectorSearchSucceeds,
        IReadOnlyDictionary<string, double> metrics) : IRetrievalHealth
    {
        public string? EmbeddedText { get; private set; }

        public bool VectorSearchPerformed { get; private set; }

        public Task<Result> CheckAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EmbeddedText = "health check";
            if (!embeddingSucceeds)
            {
                return Task.FromResult(Result.Failure(
                    Error.Failure("embedding.unavailable", "embedding service unavailable")));
            }

            if (vectorAvailable)
            {
                VectorSearchPerformed = true;
                if (!vectorSearchSucceeds)
                {
                    return Task.FromResult(Result.Failure(
                        Error.Failure("vector.unavailable", "vector search unavailable")));
                }
            }

            return Task.FromResult(Result.Success());
        }

        public IReadOnlyDictionary<string, double> GetMetrics() => metrics;
    }

    private sealed class ThrowingRetrievalHealth(string errorMessage) : IRetrievalHealth
    {
        public Task<Result> CheckAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException(errorMessage);

        public IReadOnlyDictionary<string, double> GetMetrics() =>
            throw new InvalidOperationException("Metrics are irrelevant to the failed health check.");
    }
}

[Collection(PostgreSqlApiCollection.Name)]
public sealed class RetrievalHealthPostgreSqlContractTests(PostgreSqlApiFixture fixture)
{
    [Fact]
    public async Task PostgresReadyHostStillReturnsUnavailableWhenEmbeddingHealthFails()
    {
        const string errorMessage = "OpenAI API 返回错误状态码 503: {\"error\":\"fixture unavailable\"}";
        var retrievalHealth = new FailedRetrievalHealth(errorMessage);
        await using var factory = fixture.CreateFactory(retrievalHealth: retrievalHealth);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("unhealthy", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(errorMessage, body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task NormalPostgresHostDoesNotExposeRetrievalRoutesWithoutAService()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();

        foreach (var path in new[]
                 {
                     "/health",
                     "/api/health",
                     "/health/metrics",
                     "/api/health/metrics"
                 })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    private sealed class FailedRetrievalHealth(string error) : IRetrievalHealth
    {
        public Task<Result> CheckAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure(Error.Failure("embedding.unavailable", error)));

        public IReadOnlyDictionary<string, double> GetMetrics() =>
            throw new InvalidOperationException("Metrics are irrelevant to the failed health check.");
    }
}
