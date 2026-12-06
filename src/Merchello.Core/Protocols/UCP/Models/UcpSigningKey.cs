using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Public JSON Web Key published in UCP profile <c>keys[]</c> (RFC 7517 / UCP v2026-08-25 profile.json).
/// Tolerates open kty/crv/alg vocabularies and additional public JWK members.
/// </summary>
public record UcpSigningKey
{
    private static readonly HashSet<string> ForbiddenPrivateKeyMembers = new(StringComparer.Ordinal)
    {
        "d", "p", "q", "dp", "dq", "qi", "oth", "k"
    };

    [JsonPropertyName("kid")]
    public required string Kid { get; init; }

    [JsonPropertyName("kty")]
    public required string Kty { get; init; }

    [JsonPropertyName("crv")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Crv { get; init; }

    [JsonPropertyName("x")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? X { get; init; }

    [JsonPropertyName("y")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Y { get; init; }

    [JsonPropertyName("use")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Use { get; init; } = "sig";

    [JsonPropertyName("alg")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Alg { get; init; }

    [JsonPropertyName("key_ops")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? KeyOps { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }

    /// <summary>
    /// Returns true if this JWK contains forbidden private/symmetric key material (d, p, q, dp, dq, qi, oth, k).
    /// </summary>
    public bool HasPrivateKeyMaterial()
        => AdditionalProperties != null &&
           AdditionalProperties.Keys.Any(k => ForbiddenPrivateKeyMembers.Contains(k));

    /// <summary>
    /// Returns true if this key is permitted for signature verification per RFC 7517 / UCP signatures.md.
    /// Rejects keys with use != "sig" (when present) or key_ops omitting "verify" (when present).
    /// </summary>
    public bool IsVerificationCapable()
    {
        if (!string.IsNullOrWhiteSpace(Use) &&
            !string.Equals(Use, "sig", StringComparison.Ordinal))
        {
            return false;
        }

        if (KeyOps is { Count: > 0 } &&
            !KeyOps.Any(op => string.Equals(op, "verify", StringComparison.Ordinal)))
        {
            return false;
        }

        return true;
    }
}
