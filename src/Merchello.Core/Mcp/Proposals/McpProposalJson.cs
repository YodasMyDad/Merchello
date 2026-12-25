using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// The one JSON format for proposal payloads and current values, so the two can be compared.
/// </summary>
internal static class McpProposalJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(), new McpProposalUtcDateTimeConverter() }
    };

    public static JsonObject ToObject(object value) =>
        JsonSerializer.SerializeToNode(value, value.GetType(), Options)!.AsObject();

    public static T Read<T>(JsonNode payload) where T : class =>
        payload.Deserialize<T>(Options) ?? throw new JsonException("The proposal payload is empty.");

    /// <summary>
    /// Whether the payload clears the value. Missing means unchanged, so that is not a clear.
    /// </summary>
    public static bool IsCleared(JsonObject payload, string name) =>
        payload.TryGetPropertyValue(name, out var value) && value is null;

    public static string Serialize(JsonObject payload) => payload.ToJsonString(Options);

    /// <summary>
    /// Property by name, whatever its casing; <see langword="null"/> when missing.
    /// </summary>
    public static JsonNode? GetProperty(JsonObject? source, string name)
    {
        if (source == null)
        {
            return null;
        }

        return source.TryGetPropertyValue(name, out var exact)
            ? exact
            : source.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    /// <summary>
    /// Trims all text and turns blank text into null, so what is shown is what is stored.
    /// </summary>
    public static JsonNode? Clean(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var cleanObject = new JsonObject();
                foreach (var (name, value) in obj)
                {
                    cleanObject[name] = Clean(value);
                }

                return cleanObject;
            case JsonArray array:
                return new JsonArray(array.Select(Clean).ToArray());
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>().Trim();
                return text.Length == 0 ? null : JsonValue.Create(text);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>
    /// Puts the properties of <paramref name="payload"/> over <paramref name="current"/>. Properties the payload
    /// does not have keep their current value; objects are merged the same way and lists are replaced.
    /// Use it for services that replace the whole record.
    /// </summary>
    public static T Overlay<T>(T current, JsonNode? payload) where T : class
    {
        var merged = ToObject(current);
        if (payload is JsonObject source)
        {
            Merge(merged, source);
        }

        return merged.Deserialize<T>(Options)
            ?? throw new JsonException("The proposal payload is empty.");
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (name, value) in source)
        {
            var key = target.ContainsKey(name)
                ? name
                : target.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;
            if (value is JsonObject child && target[key] is JsonObject existing)
            {
                Merge(existing, child);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }
}
