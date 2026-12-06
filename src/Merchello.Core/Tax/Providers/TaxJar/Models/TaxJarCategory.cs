using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Product tax category returned by TaxJar API v2 <c>GET /v2/categories</c>.
/// </summary>
public class TaxJarCategory
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("product_tax_code")]
    public string? ProductTaxCode { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}
