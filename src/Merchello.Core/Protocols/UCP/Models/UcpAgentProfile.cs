using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Represents a UCP Platform Profile document per UCP v2026-08-25 profile.json#/$defs/platform_schema.
/// </summary>
public class UcpAgentProfile
{
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("ucp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UcpAgentProfileMetadata? Ucp { get; set; }

    /// <summary>
    /// Canonical JWK Set (RFC 7517) containing public signing keys per UCP v2026-08-25.
    /// </summary>
    [JsonPropertyName("keys")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UcpSigningKey>? Keys { get; set; }

    /// <summary>
    /// Returns true if any JWK in <see cref="Keys"/> illegally embeds private or symmetric key material.
    /// </summary>
    public bool ContainsPrivateKeyMaterial()
        => Keys != null && Keys.Any(k => k.HasPrivateKeyMaterial());

    /// <summary>
    /// Gets the platform's declared capability names (distinct, case-insensitive).
    /// </summary>
    public IReadOnlyList<string> GetCapabilityNames()
        => Ucp?.Capabilities == null
            ? []
            : Ucp.Capabilities
                .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value is { Count: > 0 })
                .Select(kvp => kvp.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    /// <summary>
    /// Extracts whether the platform supports multiple fulfillment groups per method from its fulfillment capability config.
    /// </summary>
    public bool SupportsMultiGroupFulfillment()
    {
        if (Ucp?.Capabilities == null)
        {
            return false;
        }

        foreach (var (name, entries) in Ucp.Capabilities)
        {
            if (string.Equals(name, UcpExtensionNames.Fulfillment, StringComparison.OrdinalIgnoreCase) &&
                entries != null)
            {
                return entries.Any(e => e.Config?.SupportsMultiGroup == true);
            }
        }

        return false;
    }
}
