using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// PayPal webhook amount model supporting both Orders/Payments v2 (currency_code/value)
/// and legacy Subscriptions/Sale v1 (currency/total) formats.
/// </summary>
internal class PayPalWebhookAmount
{
    [JsonPropertyName("currency_code")]
    public string? CurrencyCode { get; set; }

    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("total")]
    public string? Total { get; set; }

    [JsonIgnore]
    public string? EffectiveValue => Value ?? Total;

    [JsonIgnore]
    public string? EffectiveCurrencyCode => CurrencyCode ?? Currency;
}
