using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Shipping product returned by Shipmondo API v3 GET /products for route-based service discovery.
/// </summary>
public class ShipmondoProduct
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("available")]
    public bool? Available { get; set; }

    [JsonPropertyName("expected_transit_time")]
    public string? ExpectedTransitTime { get; set; }

    [JsonPropertyName("carrier")]
    public ShipmondoProductCarrier? Carrier { get; set; }
}
