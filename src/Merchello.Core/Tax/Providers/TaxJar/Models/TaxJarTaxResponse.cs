using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Top-level TaxJar API v2 response wrapper for <c>POST /v2/taxes</c>.
/// </summary>
public class TaxJarTaxResponse
{
    [JsonPropertyName("tax")]
    public TaxJarTaxResult? Tax { get; set; }
}
