using AiCs.Api.Realtime;
using AiCs.Application.Conversations;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace AiCs.Api.ContractTests;

public sealed class ConversationWebSocketHubTests
{
    [Fact]
    public async Task RoomAndAllAgentBroadcastsReachOnlyTheirIntendedConnections()
    {
        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        await using var visitor = new RunningClient(hub, 42, isVisitor: true, agentId: 0);
        await using var agentInRoom = new RunningClient(hub, 42, isVisitor: false, agentId: 7);
        await using var agentElsewhere = new RunningClient(hub, 99, isVisitor: false, agentId: 8);

        await hub.PublishAsync(
            new ConversationRealtimeEvent("new_message", 42, new { value = "room" }),
            RealtimeAudience.Conversation,
            CancellationToken.None);
        await hub.PublishAsync(
            new ConversationRealtimeEvent("sentinel", 99, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);

        Assert.Equal("new_message", (await ReadFrameAsync(visitor.Socket)).GetProperty("type").GetString());
        Assert.Equal("new_message", (await ReadFrameAsync(agentInRoom.Socket)).GetProperty("type").GetString());
        Assert.Equal("sentinel", (await ReadFrameAsync(agentElsewhere.Socket)).GetProperty("type").GetString());

        await hub.PublishAsync(
            new ConversationRealtimeEvent("visitor_status_update", 42, new { online = true }),
            RealtimeAudience.AllAgents,
            CancellationToken.None);
        await hub.PublishAsync(
            new ConversationRealtimeEvent("after_global", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);

        Assert.Equal("after_global", (await ReadFrameAsync(visitor.Socket)).GetProperty("type").GetString());
        Assert.Equal("visitor_status_update", (await ReadFrameAsync(agentInRoom.Socket)).GetProperty("type").GetString());
        Assert.Equal("visitor_status_update", (await ReadFrameAsync(agentElsewhere.Socket)).GetProperty("type").GetString());
        Assert.Equal("after_global", (await ReadFrameAsync(agentInRoom.Socket)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task ConnectionCountsAndOnlineAgentIdsReflectDistinctLocalConnections()
    {
        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        var visitor = hub.Register(new FakeWebSocket(), 42, isVisitor: true, agentId: 0);
        var firstAgentTab = hub.Register(new FakeWebSocket(), 42, isVisitor: false, agentId: 7);
        var secondAgentTab = hub.Register(new FakeWebSocket(), 99, isVisitor: false, agentId: 7);
        var otherAgent = hub.Register(new FakeWebSocket(), 99, isVisitor: false, agentId: 8);

        Assert.Equal(1, hub.VisitorConnectionCount(42));
        Assert.Equal([7L, 8L], hub.GetOnlineAgentIds().OrderBy(id => id).ToArray());

        await hub.RemoveAsync(visitor);
        await hub.RemoveAsync(firstAgentTab);
        Assert.Equal(0, hub.VisitorConnectionCount(42));
        Assert.Equal([7L, 8L], hub.GetOnlineAgentIds().OrderBy(id => id).ToArray());

        await hub.RemoveAsync(secondAgentTab);
        await hub.RemoveAsync(otherAgent);
        Assert.Empty(hub.GetOnlineAgentIds());
    }

    [Fact]
    public async Task FullClientQueueRemovesSlowConnectionWithoutBlockingPublisher()
    {
        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        var socket = new FakeWebSocket();
        _ = hub.Register(socket, 42, isVisitor: true, agentId: 0);

        for (var index = 0; index < 257; index++)
        {
            await hub.PublishAsync(
                new ConversationRealtimeEvent("queued", 42, new { index }),
                RealtimeAudience.Conversation,
                CancellationToken.None);
        }

        Assert.Equal(0, hub.VisitorConnectionCount(42));
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    [Fact]
    public async Task TypingFramesUseBoundConversationAndAuthenticatedSender()
    {
        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        await using var visitor = new RunningClient(hub, 42, isVisitor: true, agentId: 0);
        await using var agent = new RunningClient(hub, 42, isVisitor: false, agentId: 7);

        visitor.Socket.ReceiveText(
            """{"type":"typing_draft","conversation_id":999,"data":{"sender_id":123,"sender_is_agent":true,"text":" hello ","seq":{"n":3}}}""");
        var visitorDraft = await ReadFrameAsync(agent.Socket);
        Assert.Equal("typing_draft", visitorDraft.GetProperty("type").GetString());
        Assert.Equal(42, visitorDraft.GetProperty("conversation_id").GetInt64());
        var visitorData = visitorDraft.GetProperty("data");
        Assert.Equal(0, visitorData.GetProperty("sender_id").GetInt64());
        Assert.False(visitorData.GetProperty("sender_is_agent").GetBoolean());
        Assert.Equal("hello", visitorData.GetProperty("text").GetString());
        Assert.Equal(3, visitorData.GetProperty("seq").GetProperty("n").GetInt32());
        var visitorSelfDraft = await ReadFrameAsync(visitor.Socket);
        Assert.Equal(0, visitorSelfDraft.GetProperty("data").GetProperty("sender_id").GetInt64());

        agent.Socket.ReceiveText(
            """{"type":"typing_draft","conversation_id":999,"data":{"sender_id":123,"sender_is_agent":false,"text":" reply "}}""");
        var agentDraft = await ReadFrameAsync(visitor.Socket);
        Assert.Equal(42, agentDraft.GetProperty("conversation_id").GetInt64());
        Assert.Equal(7, agentDraft.GetProperty("data").GetProperty("sender_id").GetInt64());
        Assert.True(agentDraft.GetProperty("data").GetProperty("sender_is_agent").GetBoolean());
        Assert.Equal("reply", agentDraft.GetProperty("data").GetProperty("text").GetString());
    }

    [Fact]
    public async Task TypingDraftIsTrimmedCappedByUtf8BytesAndBlankDraftStops()
    {
        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        await using var visitor = new RunningClient(hub, 42, isVisitor: true, agentId: 0);
        await using var agent = new RunningClient(hub, 42, isVisitor: false, agentId: 7);
        var draft = string.Concat(Enumerable.Repeat("🙂", 100));
        visitor.Socket.ReceiveText(JsonSerializer.Serialize(new
        {
            type = "typing_draft",
            data = new { text = $"  {draft}  " }
        }));

        var capped = await ReadFrameAsync(agent.Socket);
        var cappedText = capped.GetProperty("data").GetProperty("text").GetString()!;
        Assert.Equal(300, Encoding.UTF8.GetByteCount(cappedText));
        Assert.Equal(string.Concat(Enumerable.Repeat("🙂", 75)), cappedText);

        visitor.Socket.ReceiveText(
            """{"type":"typing_draft","data":{"text":"   "}}""");
        var stopped = await ReadFrameAsync(agent.Socket);
        Assert.Equal("typing_stop", stopped.GetProperty("type").GetString());
        Assert.Equal(0, stopped.GetProperty("data").GetProperty("sender_id").GetInt64());
        Assert.False(stopped.GetProperty("data").GetProperty("sender_is_agent").GetBoolean());
        Assert.False(stopped.GetProperty("data").TryGetProperty("text", out _));
    }

    [Fact]
    public async Task MalformedAndUnknownClientEventsAreIgnored()
    {
        var hub = new ConversationWebSocketHub(NullLoggerFactory.Instance);
        await using var visitor = new RunningClient(hub, 42, isVisitor: true, agentId: 0);
        await using var agent = new RunningClient(hub, 42, isVisitor: false, agentId: 7);

        visitor.Socket.ReceiveText("{ malformed");
        visitor.Socket.ReceiveText("""{"type":"unknown","data":{}}""");
        await hub.PublishAsync(
            new ConversationRealtimeEvent("sentinel", 42, new { }),
            RealtimeAudience.Conversation,
            CancellationToken.None);

        Assert.Equal("sentinel", (await ReadFrameAsync(agent.Socket)).GetProperty("type").GetString());
    }

    private static async Task<JsonElement> ReadFrameAsync(FakeWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var frame = await socket.ReadSentTextAsync(timeout.Token);
        using var document = JsonDocument.Parse(frame);
        return document.RootElement.Clone();
    }

    private sealed class RunningClient : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _run;

        public RunningClient(ConversationWebSocketHub hub, long conversationId, bool isVisitor, long agentId)
        {
            Socket = new FakeWebSocket();
            Client = hub.Register(Socket, conversationId, isVisitor, agentId);
            _run = Client.RunAsync(_lifetime.Token);
        }

        public FakeWebSocket Socket { get; }

        public ConversationWebSocketClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            await _run;
            _lifetime.Dispose();
            Socket.Dispose();
        }
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly Channel<InboundFrame> _incoming = Channel.CreateUnbounded<InboundFrame>();
        private readonly Channel<byte[]> _sent = Channel.CreateUnbounded<byte[]>();
        private int _state = (int)WebSocketState.Open;
        private InboundFrame? _currentFrame;
        private int _currentOffset;

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);

        public override string? SubProtocol => null;

        public void ReceiveText(string text) =>
            _incoming.Writer.TryWrite(new InboundFrame(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text));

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
            _currentFrame ??= await _incoming.Reader.ReadAsync(cancellationToken);
            var remaining = _currentFrame.Payload.Length - _currentOffset;
            var count = Math.Min(buffer.Count, remaining);
            Array.Copy(_currentFrame.Payload, _currentOffset, buffer.Array!, buffer.Offset, count);
            _currentOffset += count;
            var endOfMessage = _currentOffset == _currentFrame.Payload.Length;
            var result = new WebSocketReceiveResult(count, _currentFrame.Type, endOfMessage);
            if (endOfMessage)
            {
                _currentFrame = null;
                _currentOffset = 0;
            }

            return result;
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
                throw new WebSocketException("The fake socket is not open.");
            }

            if (messageType != WebSocketMessageType.Text || !endOfMessage)
            {
                throw new InvalidOperationException("Only complete text messages are supported by this test socket.");
            }

            _sent.Writer.TryWrite(buffer.ToArray());
            return Task.CompletedTask;
        }

        private sealed record InboundFrame(byte[] Payload, WebSocketMessageType Type);
    }
}
