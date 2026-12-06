using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Error response payload returned by TaxJar API v2.
/// </summary>
public class TaxJarErrorResponse
{
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("detail")]
    public string? Detail { get; set; }

    [JsonPropertyName("status")]
    public JsonElement? Status { get; set; }
}
