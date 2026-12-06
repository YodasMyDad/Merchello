using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Total price entry returned in a DHL Express product quote.
/// </summary>
public class DhlTotalPrice
{
    [JsonPropertyName("currencyType")]
    public string? CurrencyType { get; set; }

    [JsonPropertyName("priceCurrency")]
    public string? PriceCurrency { get; set; }

    [JsonPropertyName("price")]
    public decimal Price { get; set; }
}
