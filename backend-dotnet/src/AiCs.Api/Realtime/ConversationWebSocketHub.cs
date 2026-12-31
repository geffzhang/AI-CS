using AiCs.Api.Serialization;
using AiCs.Application.Conversations;
using System.Net.WebSockets;
using System.Text.Json;

namespace AiCs.Api.Realtime;

public sealed class ConversationWebSocketHub(ILoggerFactory loggerFactory) : IConversationRealtimePublisher
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly object _sync = new();
    private readonly Dictionary<long, HashSet<ConversationWebSocketClient>> _connections = [];
    private readonly HashSet<ConversationWebSocketClient> _clients = [];

    public ConversationWebSocketClient Register(
        WebSocket socket,
        long conversationId,
        bool isVisitor,
        long agentId)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(conversationId);
        if (!isVisitor && agentId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(agentId));
        }

        var client = new ConversationWebSocketClient(
            socket,
            conversationId,
            isVisitor,
            isVisitor ? 0 : agentId,
            this,
            loggerFactory.CreateLogger<ConversationWebSocketClient>());
        lock (_sync)
        {
            if (!_connections.TryGetValue(conversationId, out var clients))
            {
                clients = [];
                _connections.Add(conversationId, clients);
            }

            clients.Add(client);
            _clients.Add(client);
        }

        return client;
    }

    public Task RemoveAsync(ConversationWebSocketClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        lock (_sync)
        {
            if (!_clients.Remove(client))
            {
                return Task.CompletedTask;
            }

            if (_connections.TryGetValue(client.ConversationId, out var clients))
            {
                clients.Remove(client);
                if (clients.Count == 0)
                {
                    _connections.Remove(client.ConversationId);
                }
            }
        }

        client.Stop();
        return Task.CompletedTask;
    }

    public int VisitorConnectionCount(long conversationId)
    {
        lock (_sync)
        {
            return _connections.TryGetValue(conversationId, out var clients)
                ? clients.Count(client => client.IsVisitor)
                : 0;
        }
    }

    public IReadOnlyCollection<long> GetOnlineAgentIds()
    {
        lock (_sync)
        {
            return _clients
                .Where(client => !client.IsVisitor && client.AgentId > 0)
                .Select(client => client.AgentId)
                .Distinct()
                .ToArray();
        }
    }

    public Task PublishAsync(
        ConversationRealtimeEvent message,
        RealtimeAudience audience,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new OutboundEnvelope(message.Type, message.ConversationId, message.Data),
            JsonOptions);
        ConversationWebSocketClient[] clients;
        lock (_sync)
        {
            clients = audience switch
            {
                RealtimeAudience.Conversation when _connections.TryGetValue(message.ConversationId, out var room) =>
                    room.ToArray(),
                RealtimeAudience.Conversation => [],
                RealtimeAudience.AllAgents => _clients.Where(client => !client.IsVisitor).ToArray(),
                _ => throw new ArgumentOutOfRangeException(nameof(audience))
            };
        }

        foreach (var client in clients)
        {
            if (client.TryEnqueue(payload))
            {
                continue;
            }

            loggerFactory.CreateLogger<ConversationWebSocketHub>()
                .LogWarning("Disconnecting slow WebSocket client for conversation {ConversationId}.",
                    client.ConversationId);
            client.Abort();
            _ = RemoveAsync(client);
        }

        return Task.CompletedTask;
    }

    internal Task PublishClientEventAsync(
        ConversationRealtimeEvent message,
        CancellationToken cancellationToken) =>
        PublishAsync(message, RealtimeAudience.Conversation, cancellationToken);

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower
        };
        options.Converters.Add(new GoTimestampJsonConverter());
        return options;
    }

    private sealed record OutboundEnvelope(string Type, long ConversationId, object Data);
}
