using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

internal static class ApiControllerSupport
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static async Task<JsonBody<T>> ReadJsonAsync<T>(
        HttpRequest request,
        CancellationToken cancellationToken,
        Func<T> nullValueFactory)
        where T : class
    {
        try
        {
            var json = await ReadRequestBodyAsync(request, cancellationToken).ConfigureAwait(false);
            var firstJsonValue = GetFirstJsonValue(json);
            var value = JsonSerializer.Deserialize<T>(firstJsonValue, RequestJsonOptions);
            return new JsonBody<T>(value ?? nullValueFactory(), true);
        }
        catch (JsonException)
        {
            return new JsonBody<T>(null, false);
        }
    }

    public static async Task<JsonBody<T>> ReadJsonWithErrorMapperAsync<T>(
        HttpRequest request,
        CancellationToken cancellationToken,
        Func<string, JsonException, string> errorMapper,
        Func<T> nullValueFactory)
        where T : class
    {
        var json = await ReadRequestBodyAsync(request, cancellationToken).ConfigureAwait(false);
        var firstJsonValue = GetFirstJsonValue(json);
        try
        {
            var value = JsonSerializer.Deserialize<T>(firstJsonValue, RequestJsonOptions);
            return new JsonBody<T>(value ?? nullValueFactory(), true);
        }
        catch (JsonException exception)
        {
            return new JsonBody<T>(null, false, errorMapper(firstJsonValue, exception));
        }
    }

    private static async Task<string> ReadRequestBodyAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(
            request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string GetFirstJsonValue(string json)
    {
        var start = 0;
        while (start < json.Length && IsJsonWhitespace(json[start]))
        {
            start++;
        }

        if (start == json.Length)
        {
            return json;
        }

        foreach (var literal in new[] { "null", "true", "false" })
        {
            if (json.AsSpan(start).StartsWith(literal, StringComparison.Ordinal))
            {
                return json[..(start + literal.Length)];
            }
        }

        var utf8 = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(utf8);
        try
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return Encoding.UTF8.GetString(utf8.AsSpan(0, checked((int)reader.BytesConsumed)));
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static bool IsJsonWhitespace(char character) =>
        character is ' ' or '\t' or '\r' or '\n';

    public static bool TryParseUnsignedRouteId(string? value, out ulong id) =>
        ulong.TryParse(
            value,
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out id);

    public static bool TryParsePositiveLongRouteId(
        string? value,
        out long id,
        out bool exceedsLongRange)
    {
        id = 0;
        exceedsLongRange = false;
        if (!TryParseUnsignedRouteId(value, out var unsignedId) || unsignedId == 0)
        {
            return false;
        }

        if (unsignedId > long.MaxValue)
        {
            exceedsLongRange = true;
            return true;
        }

        id = (long)unsignedId;
        return true;
    }

    public static IActionResult Error(ControllerBase controller, int statusCode, string message) =>
        controller.StatusCode(statusCode, new ErrorResponse(message));

    public readonly record struct JsonBody<T>(
        T? Value,
        bool IsValid,
        string? ErrorMessage = null)
        where T : class;

    private sealed record ErrorResponse(string Error);
}
