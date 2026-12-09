using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Invoice payload nested under resource.invoice in PayPal Invoicing v2 webhooks.
/// </summary>
internal class PayPalWebhookInvoice
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("detail")]
    public PayPalWebhookInvoiceDetail? Detail { get; set; }

    [JsonPropertyName("amount")]
    public PayPalWebhookAmount? Amount { get; set; }

    [JsonPropertyName("payments")]
    public PayPalWebhookInvoicePayments? Payments { get; set; }
}
