using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Detail block inside a PayPal Invoicing v2 webhook invoice.
/// </summary>
internal class PayPalWebhookInvoiceDetail
{
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("invoice_number")]
    public string? InvoiceNumber { get; set; }

    [JsonPropertyName("currency_code")]
    public string? CurrencyCode { get; set; }
}
