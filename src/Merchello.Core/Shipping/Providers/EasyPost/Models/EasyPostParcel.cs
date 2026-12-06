using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Parcel dimensions (inches) and weight (ounces) for EasyPost API v2.
/// </summary>
public class EasyPostParcel
{
    [JsonPropertyName("weight")]
    public decimal Weight { get; set; }

    [JsonPropertyName("length")]
    public decimal? Length { get; set; }

    [JsonPropertyName("width")]
    public decimal? Width { get; set; }

    [JsonPropertyName("height")]
    public decimal? Height { get; set; }
}
