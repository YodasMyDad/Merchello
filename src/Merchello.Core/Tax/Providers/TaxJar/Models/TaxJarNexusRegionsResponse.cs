using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Response wrapper for TaxJar API v2 <c>GET /v2/nexus/regions</c>.
/// </summary>
public class TaxJarNexusRegionsResponse
{
    [JsonPropertyName("regions")]
    public List<TaxJarNexusRegion>? Regions { get; set; }
}
