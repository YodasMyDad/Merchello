using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Response payload representing a Revolut Merchant API order.
/// </summary>
internal sealed class RevolutOrderResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("token")]
    public string? Token { get; init; }

    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonPropertyName("amount")]
    public long? Amount { get; init; }

    [JsonPropertyName("captured_amount")]
    public long? CapturedAmount { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("order_amount")]
    public RevolutOrderAmount? OrderAmount { get; init; }

    [JsonPropertyName("checkout_url")]
    public string? CheckoutUrl { get; init; }

    [JsonPropertyName("merchant_order_data")]
    public RevolutMerchantOrderData? MerchantOrderData { get; init; }

    [JsonPropertyName("merchant_order_ext_ref")]
    public string? MerchantOrderExtRef { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>
    /// Original order ID, only returned on orders with <c>type: refund</c>.
    /// </summary>
    [JsonPropertyName("related_order_id")]
    public string? RelatedOrderId { get; init; }

    [JsonPropertyName("payments")]
    public List<RevolutOrderPayment>? Payments { get; init; }
}
