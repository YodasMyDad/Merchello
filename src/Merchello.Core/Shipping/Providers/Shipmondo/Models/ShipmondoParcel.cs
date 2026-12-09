using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Parcel payload with weight in grams and optional dimensions in centimeters for Shipmondo API v3.
/// </summary>
public class ShipmondoParcel
{
    [JsonPropertyName("quantity")]
    public int Quantity { get; set; } = 1;

    [JsonPropertyName("weight")]
    public int Weight { get; set; }

    [JsonPropertyName("length")]
    public int? Length { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }
}
