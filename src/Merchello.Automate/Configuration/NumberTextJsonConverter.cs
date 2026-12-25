using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Automate.Configuration;

/// <summary>
/// Reads a setting that holds a number or a <c>${...}</c> binding as text. Automations that were saved while the
/// setting was numeric hold a JSON number, and Umbraco Automate only resolves bindings in text settings.
/// </summary>
internal sealed class NumberTextJsonConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        if (reader.TokenType != JsonTokenType.Number)
        {
            throw new JsonException($"Expected a number or text, but found {reader.TokenType}.");
        }

        using var number = JsonDocument.ParseValue(ref reader);
        return number.RootElement.GetRawText();
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
