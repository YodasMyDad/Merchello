using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Reads and writes dates as UTC, so a date from the database equals the same date sent by an AI client.
/// A date without a time zone counts as UTC.
/// </summary>
internal sealed class McpProposalUtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            DateTimeOffset.TryParse(
                reader.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return parsed.UtcDateTime;
        }

        throw new JsonException("Expected an ISO 8601 date.");
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind == DateTimeKind.Local
            ? value.ToUniversalTime()
            : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        writer.WriteStringValue(utc.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture));
    }
}
