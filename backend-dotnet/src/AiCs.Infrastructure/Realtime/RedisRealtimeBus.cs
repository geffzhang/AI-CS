using AiCs.Application.Conversations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiCs.Infrastructure.Realtime;

public sealed class RedisRealtimeBus(
    IConversationRealtimePublisher localPublisher,
    RealtimeRedisOptions options,
    JsonSerializerOptions jsonOptions,
    ILogger<RedisRealtimeBus> logger) : IConversationRealtimePublisher, IHostedService, IAsyncDisposable
{
    private readonly string _nodeId = Guid.NewGuid().ToString("N");
    private ConnectionMultiplexer? _connection;
    private ISubscriber? _subscriber;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.IsConfigured)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        ConnectionMultiplexer? connection = null;
        try
        {
            var configuration = CreateConfigurationOptions();
            connection = await ConnectionMultiplexer.ConnectAsync(configuration).ConfigureAwait(false);
            var subscriber = connection.GetSubscriber();
            await subscriber.SubscribeAsync(RedisChannel.Literal(options.Channel), OnRedisMessage)
                .ConfigureAwait(false);
            connection.ConnectionFailed += OnConnectionFailed;
            _subscriber = subscriber;
            _connection = connection;
            connection = null;
        }
        catch (Exception exception) when (IsRedisFailure(exception))
        {
            connection?.Dispose();
            logger.LogWarning(
                "Redis realtime relay could not start; local-only delivery remains enabled ({FailureType}).",
                exception.GetType().Name);
        }
    }

    public async Task PublishAsync(
        ConversationRealtimeEvent message,
        RealtimeAudience audience,
        CancellationToken cancellationToken)
    {
        await localPublisher.PublishAsync(message, audience, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var subscriber = Volatile.Read(ref _subscriber);
        if (subscriber is null)
        {
            return;
        }

        var data = JsonSerializer.SerializeToElement(message.Data, jsonOptions);
        var envelope = new RedisWireMessage(
            message.ConversationId,
            message.Type,
            GetScope(audience),
            data,
            _nodeId);
        var payload = JsonSerializer.Serialize(envelope, jsonOptions);
        try
        {
            await subscriber.PublishAsync(RedisChannel.Literal(options.Channel), payload).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsRedisFailure(exception))
        {
            logger.LogWarning(
                "Redis realtime publish failed; local delivery remains available ({FailureType}).",
                exception.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _ = Interlocked.Exchange(ref _subscriber, null);
        Interlocked.Exchange(ref _connection, null)?.Dispose();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() =>
        await StopAsync(CancellationToken.None).ConfigureAwait(false);

    private void OnConnectionFailed(object? sender, ConnectionFailedEventArgs args) =>
        logger.LogWarning(
            "Redis realtime relay connection failed; local delivery remains available ({FailureType}).",
            args.FailureType);

    private void OnRedisMessage(RedisChannel channel, RedisValue value) =>
        _ = DeliverRemoteMessageAsync(value);

    private async Task DeliverRemoteMessageAsync(RedisValue value)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<RedisWireMessage>(value.ToString(), jsonOptions);
            if (envelope is null
                || envelope.ConversationId <= 0
                || string.IsNullOrWhiteSpace(envelope.Type)
                || string.IsNullOrWhiteSpace(envelope.Source)
                || envelope.Data.ValueKind == JsonValueKind.Undefined
                || !TryGetAudience(envelope.Scope, out var audience))
            {
                logger.LogWarning("Ignoring malformed Redis realtime event.");
                return;
            }

            if (string.Equals(envelope.Source, _nodeId, StringComparison.Ordinal))
            {
                return;
            }

            await localPublisher.PublishAsync(
                new ConversationRealtimeEvent(
                    envelope.Type,
                    envelope.ConversationId,
                    envelope.Data.Clone()),
                audience,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            logger.LogWarning("Ignoring malformed Redis realtime event.");
        }
    }

    private ConfigurationOptions CreateConfigurationOptions()
    {
        ConfigurationOptions configuration;
        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            configuration = ConfigurationOptions.Parse(options.ConnectionString);
        }
        else if (!string.IsNullOrWhiteSpace(options.RedisUrl))
        {
            configuration = CreateUrlOptions(options.RedisUrl);
        }
        else if (!string.IsNullOrWhiteSpace(options.RedisAddress))
        {
            configuration = new ConfigurationOptions();
            configuration.EndPoints.Add(options.RedisAddress);
            configuration.Password = options.RedisPassword;
            if (options.RedisDatabase.HasValue)
            {
                configuration.DefaultDatabase = options.RedisDatabase.Value;
            }
        }
        else
        {
            throw new InvalidOperationException("Redis is not configured.");
        }

        configuration.AbortOnConnectFail = true;
        configuration.ConnectTimeout = 3_000;
        configuration.ConnectRetry = 1;
        return configuration;
    }

    private static ConfigurationOptions CreateUrlOptions(string redisUrl)
    {
        if (!Uri.TryCreate(redisUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("redis" or "rediss"))
        {
            throw new FormatException("REDIS_URL must use the redis or rediss scheme.");
        }

        var configuration = new ConfigurationOptions
        {
            Ssl = uri.Scheme == "rediss"
        };
        configuration.EndPoints.Add(uri.Host, uri.IsDefaultPort ? 6379 : uri.Port);

        if (uri.UserInfo.Length > 0)
        {
            var separator = uri.UserInfo.IndexOf(':');
            if (separator < 0)
            {
                configuration.User = Uri.UnescapeDataString(uri.UserInfo);
            }
            else
            {
                configuration.User = Uri.UnescapeDataString(uri.UserInfo[..separator]);
                configuration.Password = Uri.UnescapeDataString(uri.UserInfo[(separator + 1)..]);
            }
        }

        var databaseText = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
        if (databaseText.Length > 0)
        {
            if (!int.TryParse(databaseText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var database))
            {
                throw new FormatException("REDIS_URL contains an invalid database number.");
            }

            configuration.DefaultDatabase = database;
        }

        return configuration;
    }

    private static string GetScope(RealtimeAudience audience) =>
        audience switch
        {
            RealtimeAudience.Conversation => "conversation",
            RealtimeAudience.AllAgents => "all_agents",
            _ => throw new ArgumentOutOfRangeException(nameof(audience))
        };

    private static bool TryGetAudience(string? scope, out RealtimeAudience audience)
    {
        switch (scope)
        {
            case "conversation":
                audience = RealtimeAudience.Conversation;
                return true;
            case "all_agents":
                audience = RealtimeAudience.AllAgents;
                return true;
            default:
                audience = default;
                return false;
        }
    }

    private static bool IsRedisFailure(Exception exception) =>
        exception is RedisException
            or TimeoutException
            or FormatException
            or ArgumentException
            or InvalidOperationException
            or ObjectDisposedException;

    private sealed record RedisWireMessage(
        [property: JsonPropertyName("conversation_id")] long ConversationId,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("scope")] string? Scope,
        [property: JsonPropertyName("data")] JsonElement Data,
        [property: JsonPropertyName("source")] string? Source);
}
