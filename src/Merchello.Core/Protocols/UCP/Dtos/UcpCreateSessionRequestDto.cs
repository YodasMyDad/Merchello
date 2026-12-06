using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Request payload for POST /api/v1/checkout-sessions per UCP v2026-08-25 checkout.json.
/// </summary>
public class UcpCreateSessionRequestDto
{
    [JsonPropertyName("line_items")]
    public List<UcpLineItemRequestDto>? LineItems { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("buyer")]
    public UcpBuyerInfoDto? Buyer { get; set; }

    [JsonPropertyName("context")]
    public UcpCartContextDto? Context { get; set; }

    [JsonPropertyName("signals")]
    public UcpCartSignalsDto? Signals { get; set; }

    [JsonPropertyName("attribution")]
    public JsonElement? Attribution { get; set; }

    [JsonPropertyName("discounts")]
    public UcpDiscountsRequestDto? Discounts { get; set; }

    [JsonPropertyName("fulfillment")]
    public UcpFulfillmentRequestDto? Fulfillment { get; set; }

    [JsonPropertyName("payment")]
    public UcpPaymentRequestDto? Payment { get; set; }

    [JsonPropertyName("cart_id")]
    public string? CartId { get; set; }
}
