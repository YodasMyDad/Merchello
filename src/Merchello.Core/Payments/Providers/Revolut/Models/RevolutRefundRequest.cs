using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Request payload for refunding a Revolut order.
/// </summary>
internal sealed class RevolutRefundRequest
{
    [JsonPropertyName("amount")]
    public long Amount { get; init; }

    [JsonPropertyName("currency")]
    public required string Currency { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("merchant_order_data")]
    public RevolutMerchantOrderData? MerchantOrderData { get; init; }
}
