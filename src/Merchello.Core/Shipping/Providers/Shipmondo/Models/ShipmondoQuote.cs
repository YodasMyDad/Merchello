using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Individual shipping quote item returned by Shipmondo API v3 POST /quotes/list.
/// </summary>
public class ShipmondoQuote
{
    [JsonPropertyName("carrier_code")]
    public string? CarrierCode { get; set; }

    [JsonPropertyName("product_code")]
    public string? ProductCode { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("product_name")]
    public string? ProductName { get; set; }

    [JsonPropertyName("service_codes")]
    public string? ServiceCodes { get; set; }

    [JsonPropertyName("price_before_vat")]
    public decimal? PriceBeforeVat { get; set; }

    [JsonPropertyName("price")]
    public decimal? Price { get; set; }

    [JsonPropertyName("currency_code")]
    public string? CurrencyCode { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }
}
