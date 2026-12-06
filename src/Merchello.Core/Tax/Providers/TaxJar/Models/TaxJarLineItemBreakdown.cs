using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Per-line tax breakdown returned inside <see cref="TaxJarTaxBreakdown"/>.
/// </summary>
public class TaxJarLineItemBreakdown
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("taxable_amount")]
    public decimal TaxableAmount { get; set; }

    [JsonPropertyName("tax_collectable")]
    public decimal TaxCollectable { get; set; }

    [JsonPropertyName("combined_tax_rate")]
    public decimal CombinedTaxRate { get; set; }
}
