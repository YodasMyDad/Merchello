using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Line item payload for TaxJar API v2 <c>POST/PUT /v2/transactions/orders</c>.
/// </summary>
public class TaxJarOrderTransactionLineItem
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("quantity")]
    public int Quantity { get; init; }

    [JsonPropertyName("product_identifier")]
    public string? ProductIdentifier { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("product_tax_code")]
    public string? ProductTaxCode { get; init; }

    [JsonPropertyName("unit_price")]
    public decimal UnitPrice { get; init; }

    [JsonPropertyName("discount")]
    public decimal? Discount { get; init; }

    [JsonPropertyName("sales_tax")]
    public decimal SalesTax { get; init; }
}
