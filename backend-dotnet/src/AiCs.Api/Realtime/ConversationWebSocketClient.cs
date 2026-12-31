using AiCs.Application.Conversations;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace AiCs.Api.Realtime;

public sealed class ConversationWebSocketClient
{
    private const int QueueCapacity = 256;
    private const int MaxMessageBytes = 512 * 1024;
    private const int MaxDraftBytes = 300;
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);
    private readonly WebSocket _socket;
    private readonly ConversationWebSocketHub _hub;
    private readonly IConversationRealtimePublisher _realtimePublisher;
    private readonly ILogger<ConversationWebSocketClient> _logger;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false
    });
    private int _stopped;

    internal ConversationWebSocketClient(
        WebSocket socket,
        long conversationId,
        bool isVisitor,
        long agentId,
        ConversationWebSocketHub hub,
        IConversationRealtimePublisher realtimePublisher,
        ILogger<ConversationWebSocketClient> logger)
    {
        _socket = socket;
        ConversationId = conversationId;
        IsVisitor = isVisitor;
        AgentId = agentId;
        _hub = hub;
        _realtimePublisher = realtimePublisher;
        _logger = logger;
    }

    public long ConversationId { get; }

    public bool IsVisitor { get; }

    public long AgentId { get; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var readTask = ReadLoopAsync(lifetime.Token);
        var writeTask = WriteLoopAsync(lifetime.Token);
        try
        {
            await Task.WhenAny(readTask, writeTask).ConfigureAwait(false);
            lifetime.Cancel();
            _outgoing.Writer.TryComplete();
            await Task.WhenAll(readTask, writeTask).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            _outgoing.Writer.TryComplete();
            await _hub.RemoveAsync(this).ConfigureAwait(false);
            await CloseOutputAsync().ConfigureAwait(false);
        }
    }

    internal bool TryEnqueue(byte[] message) =>
        Volatile.Read(ref _stopped) == 0 && _outgoing.Writer.TryWrite(message);

    internal void Stop()
    {
        Interlocked.Exchange(ref _stopped, 1);
        _outgoing.Writer.TryComplete();
    }

    internal void Abort()
    {
        Stop();
        _socket.Abort();
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer),
                    cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                if (message.Length + result.Count > MaxMessageBytes)
                {
                    await CloseWithStatusAsync(
                        WebSocketCloseStatus.MessageTooBig,
                        "Message too large",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                HandleIncoming(message.ToArray(), cancellationToken);
                message.SetLength(0);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException exception)
        {
            _logger.LogDebug(exception, "WebSocket read ended for conversation {ConversationId}.", ConversationId);
        }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _outgoing.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(WriteTimeout);
                await _socket.SendAsync(
                    new ArraySegment<byte>(message),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException exception)
        {
            _logger.LogDebug(exception, "WebSocket write ended for conversation {ConversationId}.", ConversationId);
        }
    }

    private void HandleIncoming(byte[] payload, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var typeElement)
                || typeElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var data = root.TryGetProperty("data", out var dataElement)
                && dataElement.ValueKind == JsonValueKind.Object
                    ? dataElement
                    : default;
            switch (typeElement.GetString())
            {
                case "typing_draft":
                    HandleTypingDraft(data, cancellationToken);
                    break;
                case "typing_stop":
                    PublishTypingStop(cancellationToken);
                    break;
            }
        }
    }

    private void HandleTypingDraft(JsonElement data, CancellationToken cancellationToken)
    {
        var text = data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("text", out var textElement)
            && textElement.ValueKind == JsonValueKind.String
                ? textElement.GetString()?.Trim() ?? ""
                : "";
        if (text.Length == 0)
        {
            PublishTypingStop(cancellationToken);
            return;
        }

        var outgoing = CreateTypingData(text: TruncateUtf8(text, MaxDraftBytes));
        if (data.TryGetProperty("seq", out var sequence))
        {
            outgoing["seq"] = sequence.Clone();
        }

        Publish("typing_draft", outgoing, cancellationToken);
    }

    private void PublishTypingStop(CancellationToken cancellationToken) =>
        Publish("typing_stop", CreateTypingData(), cancellationToken);

    private void Publish(
        string type,
        object data,
        CancellationToken cancellationToken) =>
        _ = _realtimePublisher.PublishAsync(
            new ConversationRealtimeEvent(type, ConversationId, data),
            RealtimeAudience.Conversation,
            cancellationToken);

    private Dictionary<string, object?> CreateTypingData(string? text = null)
    {
        var data = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sender_id"] = IsVisitor ? 0 : AgentId,
            ["sender_is_agent"] = !IsVisitor
        };
        if (text is not null)
        {
            data["text"] = text;
        }

        return data;
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        var byteCount = 0;
        var charCount = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (byteCount + rune.Utf8SequenceLength > maxBytes)
            {
                break;
            }

            byteCount += rune.Utf8SequenceLength;
            charCount += rune.Utf16SequenceLength;
        }

        return charCount == value.Length ? value : value[..charCount];
    }

    private async Task CloseWithStatusAsync(
        WebSocketCloseStatus closeStatus,
        string description,
        CancellationToken cancellationToken)
    {
        if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        await _socket.CloseOutputAsync(closeStatus, description, cancellationToken).ConfigureAwait(false);
    }

    private async Task CloseOutputAsync()
    {
        if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(WriteTimeout);
        try
        {
            await _socket.CloseOutputAsync(
                WebSocketCloseStatus.NormalClosure,
                "",
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
        }
        catch (WebSocketException exception)
        {
            _logger.LogDebug(exception, "WebSocket close ended for conversation {ConversationId}.", ConversationId);
        }
    }
}
