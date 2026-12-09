using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Price breakdown container per currency in a DHL Express MyDHL API rate response.
/// </summary>
public class DhlTotalPriceBreakdown
{
    [JsonPropertyName("currencyType")]
    public string? CurrencyType { get; set; }

    [JsonPropertyName("priceCurrency")]
    public string? PriceCurrency { get; set; }

    [JsonPropertyName("priceBreakdown")]
    public List<DhlPriceBreakdownItem>? PriceBreakdown { get; set; }
}
