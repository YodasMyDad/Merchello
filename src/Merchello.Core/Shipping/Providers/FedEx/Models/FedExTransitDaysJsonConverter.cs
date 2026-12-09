using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Tolerant JSON converter for FedEx <c>commit.transitDays</c>, which FedEx REST API v1 returns
/// as a structured object (<c>{ description, minimumTransitTime, maximumTransitTime }</c>)
/// while some endpoints/fixtures return a string (e.g. <c>"THREE_DAYS"</c> or <c>"3"</c>).
/// </summary>
public sealed class FedExTransitDaysJsonConverter : JsonConverter<FedExTransitDays?>
{
    public override FedExTransitDays? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = reader.GetString();
            return string.IsNullOrWhiteSpace(raw)
                ? null
                : new FedExTransitDays
                {
                    MinimumTransitTime = raw,
                    Description = raw
                };
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var days))
        {
            var text = days.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new FedExTransitDays
            {
                MinimumTransitTime = text,
                Description = text
            };
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            return new FedExTransitDays
            {
                Description = TryGetString(root, "description"),
                MinimumTransitTime = TryGetString(root, "minimumTransitTime"),
                MaximumTransitTime = TryGetString(root, "maximumTransitTime")
            };
        }

        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, FedExTransitDays? value, JsonSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        if (value.Description != null)
        {
            writer.WriteString("description", value.Description);
        }

        if (value.MinimumTransitTime != null)
        {
            writer.WriteString("minimumTransitTime", value.MinimumTransitTime);
        }

        if (value.MaximumTransitTime != null)
        {
            writer.WriteString("maximumTransitTime", value.MaximumTransitTime);
        }

        writer.WriteEndObject();
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }
}
