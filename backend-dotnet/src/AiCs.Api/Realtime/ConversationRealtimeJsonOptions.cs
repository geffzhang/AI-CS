using AiCs.Api.Serialization;
using System.Text.Json;

namespace AiCs.Api.Realtime;

public static class ConversationRealtimeJsonOptions
{
    public static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower
        };
        options.Converters.Add(new GoTimestampJsonConverter());
        return options;
    }
}
