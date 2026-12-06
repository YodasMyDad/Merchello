using System.Text.Json.Serialization;
using Merchello.Core.Protocols.UCP.Models;

namespace Merchello.Core.Protocols;

/// <summary>
/// UCP metadata envelope included at root of every UCP response per UCP v2026-08-25 ucp.json.
/// </summary>
public class UcpMetadata
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; } = "success";

    [JsonPropertyName("capabilities")]
    public required Dictionary<string, List<UcpResponseCapability>> Capabilities { get; init; }

    [JsonPropertyName("payment_handlers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<UcpPaymentHandlerDeclaration>>? PaymentHandlers { get; init; }

    [JsonPropertyName("map_order")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<string>>? MapOrder { get; init; }
}
