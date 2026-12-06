using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Response wrapper for TaxJar API v2 <c>GET /v2/categories</c>.
/// </summary>
public class TaxJarCategoriesResponse
{
    [JsonPropertyName("categories")]
    public List<TaxJarCategory>? Categories { get; set; }
}
