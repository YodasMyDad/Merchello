using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Registered nexus region returned by TaxJar API v2 <c>GET /v2/nexus/regions</c>.
/// </summary>
public class TaxJarNexusRegion
{
    [JsonPropertyName("country_code")]
    public string? CountryCode { get; set; }

    [JsonPropertyName("country")]
    public string? Country { get; set; }

    [JsonPropertyName("region_code")]
    public string? RegionCode { get; set; }

    [JsonPropertyName("region")]
    public string? Region { get; set; }
}
