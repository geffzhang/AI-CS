using System.ClientModel;
using System.ClientModel.Primitives;
using AiCs.Application.AiChat;
using Microsoft.Extensions.AI;
using OpenAI;

namespace AiCs.Infrastructure.AiChat;

public sealed class OpenAiCompatibleChatClientFactory(HttpClient? httpClient = null)
    : IAiChatClientFactory
{
    private const string DefaultModelId = "unspecified";
    private const string ChatCompletionsSuffix = "/chat/completions";

    public IChatClient Create(string apiUrl, string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        var options = new OpenAIClientOptions
        {
            Endpoint = NormalizeEndpoint(apiUrl)
        };
        if (httpClient is not null)
        {
            options.Transport = new HttpClientPipelineTransport(httpClient);
        }

        var client = new OpenAIClient(new ApiKeyCredential(apiKey), options)
            .GetChatClient(DefaultModelId)
            .AsIChatClient();
        return client;
    }

    private static Uri NormalizeEndpoint(string apiUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiUrl);
        if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var configuredUri)
            || configuredUri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("A valid HTTP or HTTPS API URL is required.", nameof(apiUrl));
        }

        var builder = new UriBuilder(configuredUri)
        {
            Query = string.Empty,
            Fragment = string.Empty
        };
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith(ChatCompletionsSuffix, StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^ChatCompletionsSuffix.Length];
        }

        if (path.Length == 0)
        {
            path = "/v1";
        }

        builder.Path = path;
        return builder.Uri;
    }
}
