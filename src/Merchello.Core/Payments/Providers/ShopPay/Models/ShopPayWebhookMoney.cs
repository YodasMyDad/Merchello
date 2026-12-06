using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.ShopPay.Models;

/// <summary>
/// Represents a paired amount and ISO currency code in a Shopify webhook money set.
/// </summary>
internal sealed class ShopPayWebhookMoney
{
    [JsonPropertyName("amount")]
    public string? Amount { get; init; }

    [JsonPropertyName("currency_code")]
    public string? CurrencyCode { get; init; }
}
