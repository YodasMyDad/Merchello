using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Jurisdiction information returned by TaxJar API v2.
/// </summary>
public class TaxJarJurisdictions
{
    [JsonPropertyName("country")]
    public string? Country { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("county")]
    public string? County { get; set; }

    [JsonPropertyName("city")]
    public string? City { get; set; }
}
