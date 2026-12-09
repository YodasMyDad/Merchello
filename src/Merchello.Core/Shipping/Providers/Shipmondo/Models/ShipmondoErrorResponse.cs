using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Error response body returned by Shipmondo API v3.
/// </summary>
public class ShipmondoErrorResponse
{
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("errors")]
    public List<string>? Errors { get; set; }
}
