using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Payments summary block inside a PayPal Invoicing v2 webhook invoice.
/// </summary>
internal class PayPalWebhookInvoicePayments
{
    [JsonPropertyName("paid_amount")]
    public PayPalWebhookAmount? PaidAmount { get; set; }

    [JsonPropertyName("transactions")]
    public List<PayPalWebhookInvoiceTransaction>? Transactions { get; set; }
}
