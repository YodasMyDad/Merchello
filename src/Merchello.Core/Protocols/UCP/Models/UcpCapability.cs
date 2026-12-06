using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Capability or extension declaration per UCP v2026-08-25 capability.json.
/// Keyed by reverse-domain capability name in <c>ucp.capabilities</c>.
/// </summary>
public record UcpCapability
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("spec")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Spec { get; init; }

    [JsonPropertyName("schema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Schema { get; init; }

    /// <summary>
    /// Parent capability name (string) or parent capability names (string[]) for extensions.
    /// Absent for root capabilities.
    /// </summary>
    [JsonPropertyName("extends")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Extends { get; init; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }

    [JsonPropertyName("config")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Config { get; init; }

    /// <summary>
    /// Extracts normalized parent capability names from single-string or array <see cref="Extends"/>.
    /// </summary>
    public IReadOnlyList<string> GetExtendedParents()
    {
        if (Extends == null)
        {
            return [];
        }

        if (Extends is string single)
        {
            return string.IsNullOrWhiteSpace(single) ? [] : [single];
        }

        if (Extends is IEnumerable<string> enumerable)
        {
            return enumerable.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }

        if (Extends is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var value = element.GetString();
                return string.IsNullOrWhiteSpace(value) ? [] : [value];
            }

            if (element.ValueKind == JsonValueKind.Array)
            {
                return element.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Cast<string>()
                    .ToList();
            }
        }

        return [];
    }
}
