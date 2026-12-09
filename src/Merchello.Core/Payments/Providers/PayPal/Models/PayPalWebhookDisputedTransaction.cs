using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Disputed transaction reference inside a PayPal dispute webhook resource.
/// </summary>
internal class PayPalWebhookDisputedTransaction
{
    [JsonPropertyName("seller_transaction_id")]
    public string? SellerTransactionId { get; set; }

    [JsonPropertyName("buyer_transaction_id")]
    public string? BuyerTransactionId { get; set; }

    [JsonPropertyName("custom")]
    public string? Custom { get; set; }

    [JsonPropertyName("gross_amount")]
    public PayPalWebhookAmount? GrossAmount { get; set; }
}
