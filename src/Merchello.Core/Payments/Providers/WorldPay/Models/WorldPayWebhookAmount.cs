using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPayWebhookAmount
{
    [JsonPropertyName("value")]
    public long Value { get; set; }

    [JsonPropertyName("currencyCode")]
    public string? CurrencyCode { get; set; }

    [JsonPropertyName("exponent")]
    public int? Exponent { get; set; }
}
