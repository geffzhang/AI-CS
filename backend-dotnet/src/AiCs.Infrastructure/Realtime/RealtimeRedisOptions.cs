using Microsoft.Extensions.Configuration;
using System.Globalization;

namespace AiCs.Infrastructure.Realtime;

public sealed record RealtimeRedisOptions(
    string? ConnectionString,
    string? RedisUrl,
    string? RedisAddress,
    string? RedisPassword,
    int? RedisDatabase,
    string Channel)
{
    public const string DefaultChannel = "ai_cs:ws_events";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ConnectionString)
        || !string.IsNullOrWhiteSpace(RedisUrl)
        || !string.IsNullOrWhiteSpace(RedisAddress);

    public static RealtimeRedisOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration["Realtime:Redis:ConnectionString"];
        var redisUrl = configuration["REDIS_URL"];
        var redisAddress = configuration["REDIS_ADDR"];
        string? redisPassword = null;
        int? redisDatabase = null;

        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            redisUrl = null;
            redisAddress = null;
        }
        else if (!string.IsNullOrWhiteSpace(redisUrl))
        {
            redisAddress = null;
        }
        else if (!string.IsNullOrWhiteSpace(redisAddress))
        {
            redisPassword = configuration["REDIS_PASSWORD"];
            var databaseText = configuration["REDIS_DB"];
            if (int.TryParse(databaseText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var database))
            {
                redisDatabase = database;
            }
        }

        var channel = configuration["Realtime:Redis:Channel"];
        if (string.IsNullOrWhiteSpace(channel)
            || string.Equals(channel, DefaultChannel, StringComparison.Ordinal))
        {
            channel = configuration["REDIS_WS_CHANNEL"];
        }

        if (string.IsNullOrWhiteSpace(channel))
        {
            channel = DefaultChannel;
        }

        return new RealtimeRedisOptions(
            string.IsNullOrWhiteSpace(connectionString) ? null : connectionString,
            string.IsNullOrWhiteSpace(redisUrl) ? null : redisUrl,
            string.IsNullOrWhiteSpace(redisAddress) ? null : redisAddress,
            string.IsNullOrWhiteSpace(redisPassword) ? null : redisPassword,
            redisDatabase,
            channel);
    }
}
