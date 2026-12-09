using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Webhook event payload delivered by the Revolut Merchant API.
/// </summary>
internal sealed class RevolutWebhookEvent
{
    [JsonPropertyName("event")]
    public string? Event { get; init; }

    [JsonPropertyName("order_id")]
    public string? OrderId { get; init; }

    [JsonPropertyName("merchant_order_data")]
    public RevolutMerchantOrderData? MerchantOrderData { get; init; }

    [JsonPropertyName("merchant_order_ext_ref")]
    public string? MerchantOrderExtRef { get; init; }

    [JsonPropertyName("timestamp")]
    public string? Timestamp { get; init; }

    [JsonPropertyName("dispute_id")]
    public string? DisputeId { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    [JsonPropertyName("due_by")]
    public string? DueBy { get; init; }

    [JsonPropertyName("payout_id")]
    public string? PayoutId { get; init; }

    /// <summary>
    /// Optional minor-unit amount included in offline test webhook simulator payloads.
    /// </summary>
    [JsonPropertyName("amount")]
    public long? Amount { get; init; }

    /// <summary>
    /// Optional ISO 4217 currency code included in offline test webhook simulator payloads.
    /// </summary>
    [JsonPropertyName("currency")]
    public string? Currency { get; init; }
}
