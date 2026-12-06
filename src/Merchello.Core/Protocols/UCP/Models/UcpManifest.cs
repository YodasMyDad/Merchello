using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// UCP Business Profile Document hosted at /.well-known/ucp per UCP v2026-08-25 profile.json#/$defs/business_schema.
/// </summary>
public record UcpManifest
{
    [JsonPropertyName("ucp")]
    public required UcpManifestMetadata Ucp { get; init; }

    [JsonPropertyName("keys")]
    public required List<UcpSigningKey> Keys { get; init; }
}
