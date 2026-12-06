using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Line item in a TaxJar API v2 tax calculation request.
/// </summary>
public class TaxJarLineItemRequest
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("quantity")]
    public int Quantity { get; init; }

    [JsonPropertyName("unit_price")]
    public decimal UnitPrice { get; init; }

    [JsonPropertyName("product_tax_code")]
    public string? ProductTaxCode { get; init; }
}
