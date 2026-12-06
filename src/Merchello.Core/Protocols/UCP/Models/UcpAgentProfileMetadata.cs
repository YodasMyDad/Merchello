using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// UCP metadata block inside a platform profile document (UCP v2026-08-25 ucp.json#/$defs/platform_schema).
/// </summary>
public class UcpAgentProfileMetadata
{
    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }

    [JsonPropertyName("services")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<UcpServiceBinding>>? Services { get; set; }

    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<UcpAgentCapability>>? Capabilities { get; set; }

    [JsonPropertyName("payment_handlers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<UcpPaymentHandlerDeclaration>>? PaymentHandlers { get; set; }
}
