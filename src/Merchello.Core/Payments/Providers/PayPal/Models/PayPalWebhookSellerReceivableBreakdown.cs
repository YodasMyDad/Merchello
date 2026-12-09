using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Settlement breakdown attached to PayPal capture webhook resources.
/// </summary>
internal class PayPalWebhookSellerReceivableBreakdown
{
    [JsonPropertyName("gross_amount")]
    public PayPalWebhookAmount? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public PayPalWebhookAmount? PaypalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public PayPalWebhookAmount? NetAmount { get; set; }

    [JsonPropertyName("receivable_amount")]
    public PayPalWebhookAmount? ReceivableAmount { get; set; }

    [JsonPropertyName("exchange_rate")]
    public PayPalWebhookExchangeRate? ExchangeRate { get; set; }
}
