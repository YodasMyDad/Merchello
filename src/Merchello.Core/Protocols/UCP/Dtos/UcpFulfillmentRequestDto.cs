using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Fulfillment request payload per UCP v2026-08-25 fulfillment.json.
/// </summary>
public class UcpFulfillmentRequestDto
{
    [JsonPropertyName("methods")]
    public List<UcpFulfillmentMethodRequestDto>? Methods { get; set; }
}
