using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Exchange rate entry inside a PayPal webhook seller_receivable_breakdown.
/// </summary>
internal class PayPalWebhookExchangeRate
{
    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("source_currency")]
    public string? SourceCurrency { get; set; }

    [JsonPropertyName("target_currency")]
    public string? TargetCurrency { get; set; }
}
