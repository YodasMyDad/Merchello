using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Request payload for POST /payments on Quickpay API v10.
/// </summary>
internal sealed class QuickpayCreatePaymentRequest
{
    [JsonPropertyName("currency")]
    public required string Currency { get; set; }

    [JsonPropertyName("order_id")]
    public required string OrderId { get; set; }

    [JsonPropertyName("variables")]
    public Dictionary<string, string>? Variables { get; set; }

    [JsonPropertyName("basket")]
    public List<QuickpayBasketItem>? Basket { get; set; }
}
