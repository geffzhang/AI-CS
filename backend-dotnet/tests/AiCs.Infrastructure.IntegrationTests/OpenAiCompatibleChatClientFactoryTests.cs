using System.Net;
using System.Text;
using System.Text.Json;
using AiCs.Infrastructure.AiChat;
using Microsoft.Extensions.AI;

namespace AiCs.Infrastructure.IntegrationTests;

public sealed class OpenAiCompatibleChatClientFactoryTests
{
    [Theory]
    [InlineData("https://provider.test/v1/chat/completions", "provider.test", "/v1/chat/completions")]
    [InlineData("https://proxy.test/custom/v1/chat/completions", "proxy.test", "/custom/v1/chat/completions")]
    [InlineData("https://proxy.test/custom/v1", "proxy.test", "/custom/v1/chat/completions")]
    public async Task SendsOpenAiChatRequestToNormalizedEndpointWithoutLeakingKey(
        string configuredUrl,
        string expectedHost,
        string expectedPath)
    {
        const string apiKey = "factory-test-secret";
        var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var factory = new OpenAiCompatibleChatClientFactory(httpClient);
        using var client = factory.Create(configuredUrl, apiKey);

        var response = await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "system instructions"),
                new ChatMessage(ChatRole.User, "customer question")
            ],
            new ChatOptions { ModelId = "configured-model" });

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(expectedHost, handler.Host);
        Assert.Equal(expectedPath, handler.Path);
        Assert.Equal($"Bearer {apiKey}", handler.Authorization);
        Assert.Equal("configured-model", handler.Body.RootElement.GetProperty("model").GetString());
        Assert.Equal(
            new[] { "system", "user" },
            handler.Body.RootElement.GetProperty("messages")
                .EnumerateArray()
                .Select(message => message.GetProperty("role").GetString()));
        Assert.Equal(
            new[] { "system instructions", "customer question" },
            handler.Body.RootElement.GetProperty("messages")
                .EnumerateArray()
                .Select(message => message.GetProperty("content").GetString()));
        Assert.DoesNotContain(
            apiKey,
            handler.Body.RootElement.GetRawText(),
            StringComparison.Ordinal);
        Assert.Equal("provider reply", response.Text);
        Assert.DoesNotContain(apiKey, JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }

        public string? Path { get; private set; }

        public string? Host { get; private set; }

        public string? Authorization { get; private set; }

        public JsonDocument Body { get; private set; } = JsonDocument.Parse("{}");

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Method = request.Method;
            Host = request.RequestUri?.Host;
            Path = request.RequestUri?.AbsolutePath;
            Authorization = request.Headers.Authorization?.ToString();
            Body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"id":"chatcmpl-test","object":"chat.completion","created":1,"model":"configured-model","choices":[{"index":0,"message":{"role":"assistant","content":"provider reply"},"finish_reason":"stop"}]}
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
