using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Request payload for PUT /api/v1/carts/{id} per UCP v2026-08-25 cart.json + discount.json + buyer_consent.json.
/// </summary>
public class UcpUpdateCartRequestDto
{
    [JsonPropertyName("line_items")]
    public List<UcpLineItemRequestDto>? LineItems { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("context")]
    public UcpCartContextDto? Context { get; set; }

    [JsonPropertyName("signals")]
    public UcpCartSignalsDto? Signals { get; set; }

    [JsonPropertyName("attribution")]
    public JsonElement? Attribution { get; set; }

    [JsonPropertyName("buyer")]
    public UcpBuyerInfoDto? Buyer { get; set; }

    [JsonPropertyName("discounts")]
    public UcpDiscountsRequestDto? Discounts { get; set; }
}
