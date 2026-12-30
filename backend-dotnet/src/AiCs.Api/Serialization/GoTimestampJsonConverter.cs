using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiCs.Api.Serialization;

public sealed class GoTimestampJsonConverter : JsonConverterFactory
{
    // Go's conversation summaries and read receipts use timeFormat, not raw message precision.
    internal static string Timestamp(DateTimeOffset? value) => value switch
    {
        null => "",
        { } time when time == DateTimeOffset.MinValue => "0001-01-01T00:00:00Z",
        { } time => Format(time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond)))
    };

    public override bool CanConvert(Type typeToConvert) =>
        typeToConvert == typeof(DateTimeOffset) || typeToConvert == typeof(DateTime);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        typeToConvert == typeof(DateTimeOffset)
            ? new DateTimeOffsetConverter()
            : typeToConvert == typeof(DateTime)
                ? new DateTimeConverter()
                : throw new ArgumentException("The converter only supports DateTime and DateTimeOffset.", nameof(typeToConvert));

    private static string Format(DateTimeOffset value)
    {
        var local = value.ToLocalTime();
        var dateTime = local.DateTime;
        var formatted = dateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var fractionalMilliseconds =
            dateTime.Ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMillisecond;
        if (fractionalMilliseconds != 0)
        {
            formatted += "." + fractionalMilliseconds.ToString("D3", CultureInfo.InvariantCulture).TrimEnd('0');
        }

        var offset = local.Offset;
        if (offset == TimeSpan.Zero)
        {
            return formatted + "Z";
        }

        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return formatted + sign + offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);
    }

    private static void WriteTimestamp(Utf8JsonWriter writer, DateTimeOffset value) =>
        writer.WriteRawValue($"\"{Format(value)}\"", skipInputValidation: false);

    private sealed class DateTimeOffsetConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options) =>
            DateTimeOffset.Parse(
                reader.GetString()!,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind);

        public override void Write(
            Utf8JsonWriter writer,
            DateTimeOffset value,
            JsonSerializerOptions options) =>
            WriteTimestamp(writer, value);
    }

    private sealed class DateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options) =>
            DateTime.Parse(
                reader.GetString()!,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind);

        public override void Write(
            Utf8JsonWriter writer,
            DateTime value,
            JsonSerializerOptions options)
        {
            var timestamp = value.Kind switch
            {
                DateTimeKind.Unspecified => new DateTimeOffset(
                    value,
                    TimeZoneInfo.Local.GetUtcOffset(value)),
                _ => new DateTimeOffset(value)
            };
            WriteTimestamp(writer, timestamp);
        }
    }
}
