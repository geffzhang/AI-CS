using AiCs.Api.Realtime;
using AiCs.Application.Conversations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using AiCs.Infrastructure.Realtime;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Testcontainers.Redis;

namespace AiCs.Api.ContractTests;

public sealed class RedisRealtimeBusTests
{
    [Fact]
    public async Task RelaysConversationTypingAndGlobalAgentEventsAcrossNodesWithoutEcho()
    {
        await using var redis = new RedisBuilder("redis:7.4-alpine").Build();
        await redis.StartAsync();

        const string channel = "ai_cs:ws_events:contract";
        var connectionString = redis.GetConnectionString();
        var optionsA = RealtimeRedisOptions.FromConfiguration(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["REDIS_URL"] = $"redis://{connectionString}/0",
                    ["REDIS_WS_CHANNEL"] = channel
                })
                .Build());
        var optionsB = RealtimeRedisOptions.FromConfiguration(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["REDIS_ADDR"] = connectionString,
                    ["REDIS_DB"] = "0",
                    ["REDIS_WS_CHANNEL"] = channel
                })
                .Build());
        var hubA = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        var hubB = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        await using var busA = new RedisRealtimeBus(
            hubA, optionsA, ConversationRealtimeJsonOptions.Create(), NullLogger<RedisRealtimeBus>.Instance);
        await using var busB = new RedisRealtimeBus(
            hubB, optionsB, ConversationRealtimeJsonOptions.Create(), NullLogger<RedisRealtimeBus>.Instance);
        await busA.StartAsync(CancellationToken.None);
        await busB.StartAsync(CancellationToken.None);

        await using var visitorA = new RunningClient(hubA, 42, true, 0, busA);
        await using var agentA = new RunningClient(hubA, 42, false, 7, busA);
        await using var otherAgentA = new RunningClient(hubA, 99, false, 8, busA);
        await using var visitorB = new RunningClient(hubB, 42, true, 0, busB);
        await using var agentB = new RunningClient(hubB, 42, false, 7, busB);
        await using var otherAgentB = new RunningClient(hubB, 99, false, 8, busB);

        await busA.PublishAsync(
            new ConversationRealtimeEvent("room_probe", 42, new { value = "room" }),
            RealtimeAudience.Conversation,
            CancellationToken.None);
        await AssertFrameTypeAsync(visitorA, "room_probe");
        await AssertFrameTypeAsync(agentA, "room_probe");
        var remoteFrame = await AssertFrameTypeAsync(visitorB, "room_probe");
        await AssertFrameTypeAsync(agentB, "room_probe");
        Assert.Equal(
            new[] { "conversation_id", "data", "type" },
            remoteFrame.EnumerateObject().Select(property => property.Name).OrderBy(name => name).ToArray());

        await busB.PublishAsync(
            new ConversationRealtimeEvent("room_barrier", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);
        await AssertFrameTypeAsync(visitorA, "room_barrier");
        await AssertFrameTypeAsync(agentA, "room_barrier");
        await AssertFrameTypeAsync(visitorB, "room_barrier");
        await AssertFrameTypeAsync(agentB, "room_barrier");

        visitorA.Socket.ReceiveText("""{"type":"typing_draft","data":{"text":"draft"}}""");
        await AssertFrameTypeAsync(visitorA, "typing_draft");
        await AssertFrameTypeAsync(agentA, "typing_draft");
        await AssertFrameTypeAsync(visitorB, "typing_draft");
        await AssertFrameTypeAsync(agentB, "typing_draft");

        await busB.PublishAsync(
            new ConversationRealtimeEvent("typing_barrier", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);
        await AssertFrameTypeAsync(visitorA, "typing_barrier");
        await AssertFrameTypeAsync(agentA, "typing_barrier");
        await AssertFrameTypeAsync(visitorB, "typing_barrier");
        await AssertFrameTypeAsync(agentB, "typing_barrier");

        await busA.PublishAsync(
            new ConversationRealtimeEvent("visitor_status_update", 42, new { is_online = true }),
            RealtimeAudience.AllAgents,
            CancellationToken.None);
        await AssertFrameTypeAsync(agentA, "visitor_status_update");
        await AssertFrameTypeAsync(otherAgentA, "visitor_status_update");
        await AssertFrameTypeAsync(agentB, "visitor_status_update");
        await AssertFrameTypeAsync(otherAgentB, "visitor_status_update");

        await busB.PublishAsync(
            new ConversationRealtimeEvent("global_barrier", 42, new { }),
            RealtimeAudience.AllAgents,
            CancellationToken.None);
        await AssertFrameTypeAsync(agentA, "global_barrier");
        await AssertFrameTypeAsync(otherAgentA, "global_barrier");
        await AssertFrameTypeAsync(agentB, "global_barrier");
        await AssertFrameTypeAsync(otherAgentB, "global_barrier");

        await busB.PublishAsync(
            new ConversationRealtimeEvent("visitor_probe", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);
        await AssertFrameTypeAsync(visitorA, "visitor_probe");
        await AssertFrameTypeAsync(visitorB, "visitor_probe");

        await redis.StopAsync();
        await busA.PublishAsync(
            new ConversationRealtimeEvent("runtime_fallback", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);
        await AssertFrameTypeAsync(visitorA, "runtime_fallback");
    }

    [Fact]
    public async Task EmptyRedisConfigurationKeepsLocalPublicationAvailable()
    {
        var options = RealtimeRedisOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build());
        Assert.False(options.IsConfigured);

        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        await using var bus = new RedisRealtimeBus(
            hub, options, ConversationRealtimeJsonOptions.Create(), NullLogger<RedisRealtimeBus>.Instance);
        await bus.StartAsync(CancellationToken.None);
        await using var client = new RunningClient(hub, 42, true, 0, bus);

        await bus.PublishAsync(
            new ConversationRealtimeEvent("local_only", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);

        await AssertFrameTypeAsync(client, "local_only");
    }

    [Fact]
    public void LegacyRedisEnvironmentValuesFollowGoPrecedenceAndChannelRules()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["REDIS_URL"] = "rediss://default:p%40ss@cache.example:6380/3",
                ["REDIS_ADDR"] = "fallback.example:6379",
                ["REDIS_PASSWORD"] = "ignored-password",
                ["REDIS_DB"] = "9",
                ["REDIS_WS_CHANNEL"] = "legacy:events",
                ["Realtime:Redis:Channel"] = RealtimeRedisOptions.DefaultChannel
            })
            .Build();

        var options = RealtimeRedisOptions.FromConfiguration(configuration);

        Assert.Equal("rediss://default:p%40ss@cache.example:6380/3", options.RedisUrl);
        Assert.Null(options.RedisAddress);
        Assert.Null(options.RedisPassword);
        Assert.Null(options.RedisDatabase);
        Assert.Equal("legacy:events", options.Channel);
    }

    [Fact]
    public void AddressConfigurationMapsPasswordAndDatabaseAndModernValuesWin()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["REDIS_ADDR"] = "cache.example:6380",
                ["REDIS_PASSWORD"] = "synthetic-password",
                ["REDIS_DB"] = "4",
                ["REDIS_WS_CHANNEL"] = "legacy:events"
            })
            .Build();

        var legacyOptions = RealtimeRedisOptions.FromConfiguration(configuration);

        Assert.Equal("cache.example:6380", legacyOptions.RedisAddress);
        Assert.Equal("synthetic-password", legacyOptions.RedisPassword);
        Assert.Equal(4, legacyOptions.RedisDatabase);
        Assert.Equal("legacy:events", legacyOptions.Channel);

        var modernConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Realtime:Redis:ConnectionString"] = "modern.example:6381,password=modern-password",
                ["Realtime:Redis:Channel"] = "modern:events",
                ["REDIS_URL"] = "redis://legacy.example:6379",
                ["REDIS_ADDR"] = "fallback.example:6379",
                ["REDIS_PASSWORD"] = "legacy-password",
                ["REDIS_DB"] = "8",
                ["REDIS_WS_CHANNEL"] = "old:events"
            })
            .Build();

        var modernOptions = RealtimeRedisOptions.FromConfiguration(modernConfiguration);

        Assert.Equal("modern.example:6381,password=modern-password", modernOptions.ConnectionString);
        Assert.Null(modernOptions.RedisUrl);
        Assert.Null(modernOptions.RedisAddress);
        Assert.Equal("modern:events", modernOptions.Channel);
    }

    [Fact]
    public async Task ConnectionFailureKeepsLocalPublisherAndRedactsCredentials()
    {
        using var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Warning);
            logging.AddProvider(loggerProvider);
        });
        var connectionString = "127.0.0.1:1,password=synthetic-secret";
        var options = CreateOptions(connectionString, "ai_cs:ws_events:failure");
        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        await using var bus = new RedisRealtimeBus(
            hub, options, ConversationRealtimeJsonOptions.Create(), loggerFactory.CreateLogger<RedisRealtimeBus>());

        await bus.StartAsync(CancellationToken.None);

        Assert.DoesNotContain(connectionString, loggerProvider.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-secret", loggerProvider.Output, StringComparison.Ordinal);
        await using var client = new RunningClient(hub, 42, true, 0, bus);
        await bus.PublishAsync(
            new ConversationRealtimeEvent("local_after_failure", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);
        await AssertFrameTypeAsync(client, "local_after_failure");
    }

    private static RealtimeRedisOptions CreateOptions(string connectionString, string channel) =>
        RealtimeRedisOptions.FromConfiguration(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Realtime:Redis:ConnectionString"] = connectionString,
                    ["Realtime:Redis:Channel"] = channel
                })
                .Build());

    private static async Task<JsonElement> AssertFrameTypeAsync(RunningClient client, string expectedType)
    {
        var frame = await client.ReadFrameAsync();
        Assert.Equal(expectedType, frame.GetProperty("type").GetString());
        return frame;
    }

    private sealed class RunningClient : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _run;

        public RunningClient(
            ConversationWebSocketHub hub,
            long conversationId,
            bool isVisitor,
            long agentId,
            IConversationRealtimePublisher publisher)
        {
            Socket = new TestWebSocket();
            var client = hub.Register(Socket, conversationId, isVisitor, agentId, publisher);
            _run = client.RunAsync(_lifetime.Token);
        }

        public TestWebSocket Socket { get; }

        public async Task<JsonElement> ReadFrameAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frame = await Socket.ReadSentTextAsync(timeout.Token);
            using var document = JsonDocument.Parse(frame);
            return document.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            await _run;
            _lifetime.Dispose();
            Socket.Dispose();
        }
    }

    private sealed class TestWebSocket : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _sent = Channel.CreateUnbounded<byte[]>();
        private int _state = (int)WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);

        public override string? SubProtocol => null;

        public void ReceiveText(string text) => _incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async Task<string> ReadSentTextAsync(CancellationToken cancellationToken) =>
            Encoding.UTF8.GetString(await _sent.Reader.ReadAsync(cancellationToken));

        public override void Abort()
        {
            Interlocked.Exchange(ref _state, (int)WebSocketState.Aborted);
            _incoming.Writer.TryComplete();
            _sent.Writer.TryComplete();
        }

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref _state, (int)WebSocketState.Closed);
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref _state, (int)WebSocketState.CloseSent);
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            Interlocked.Exchange(ref _state, (int)WebSocketState.Closed);
            _incoming.Writer.TryComplete();
            _sent.Writer.TryComplete();
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            var payload = await _incoming.Reader.ReadAsync(cancellationToken);
            Array.Copy(payload, 0, buffer.Array!, buffer.Offset, payload.Length);
            return new WebSocketReceiveResult(payload.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (State != WebSocketState.Open)
            {
                throw new WebSocketException("The test socket is not open.");
            }

            if (messageType != WebSocketMessageType.Text || !endOfMessage)
            {
                throw new InvalidOperationException("Only complete text messages are supported.");
            }

            _sent.Writer.TryWrite(buffer.ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public string Output => string.Join(Environment.NewLine, _messages);

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                if (exception is not null)
                {
                    message = $"{message} {exception}";
                }

                messages.Enqueue(message);
            }
        }
    }
}
