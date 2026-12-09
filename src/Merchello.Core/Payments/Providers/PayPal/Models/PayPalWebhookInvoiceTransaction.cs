using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Individual payment transaction inside a PayPal Invoicing v2 webhook invoice.
/// </summary>
internal class PayPalWebhookInvoiceTransaction
{
    [JsonPropertyName("payment_id")]
    public string? PaymentId { get; set; }

    [JsonPropertyName("amount")]
    public PayPalWebhookAmount? Amount { get; set; }
}
