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

    [JsonPropertyName("country_tax_rate")]
    public decimal CountryTaxRate { get; set; }

    [JsonPropertyName("country_tax_collectable")]
    public decimal CountryTaxCollectable { get; set; }

    [JsonPropertyName("gst_tax_rate")]
    public decimal GstTaxRate { get; set; }

    [JsonPropertyName("gst")]
    public decimal Gst { get; set; }

    [JsonPropertyName("pst_tax_rate")]
    public decimal PstTaxRate { get; set; }

    [JsonPropertyName("pst")]
    public decimal Pst { get; set; }

    [JsonPropertyName("qst_tax_rate")]
    public decimal QstTaxRate { get; set; }

    [JsonPropertyName("qst")]
    public decimal Qst { get; set; }
}
