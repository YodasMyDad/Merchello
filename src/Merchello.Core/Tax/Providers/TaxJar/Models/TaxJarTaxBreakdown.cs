using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Breakdown section of a TaxJar API v2 tax calculation response.
/// </summary>
public class TaxJarTaxBreakdown
{
    [JsonPropertyName("taxable_amount")]
    public decimal TaxableAmount { get; set; }

    [JsonPropertyName("tax_collectable")]
    public decimal TaxCollectable { get; set; }

    [JsonPropertyName("combined_tax_rate")]
    public decimal CombinedTaxRate { get; set; }

    [JsonPropertyName("shipping")]
    public TaxJarShippingBreakdown? Shipping { get; set; }

    [JsonPropertyName("line_items")]
    public List<TaxJarLineItemBreakdown>? LineItems { get; set; }
}
