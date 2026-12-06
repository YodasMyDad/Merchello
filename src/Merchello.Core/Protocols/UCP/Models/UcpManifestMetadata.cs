using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// UCP metadata for business discovery profiles per UCP v2026-08-25 ucp.json#/$defs/business_schema.
/// </summary>
public record UcpManifestMetadata
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("supported_versions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? SupportedVersions { get; init; }

    [JsonPropertyName("services")]
    public required Dictionary<string, List<UcpServiceBinding>> Services { get; init; }

    [JsonPropertyName("capabilities")]
    public required Dictionary<string, List<UcpCapability>> Capabilities { get; init; }

    [JsonPropertyName("payment_handlers")]
    public required Dictionary<string, List<UcpPaymentHandlerDeclaration>> PaymentHandlers { get; init; }

    [JsonPropertyName("map_order")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<string>>? MapOrder { get; init; }
}
