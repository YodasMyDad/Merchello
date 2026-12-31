using System.Text.Json.Serialization;

namespace Merchello.Core.Fulfilment.Providers.ShipBob.Models;

/// <summary>
/// Package measurements.
/// </summary>
public sealed record ShipBobMeasurements
{
    [JsonPropertyName("length_in")]
    public decimal? Length { get; init; }

    [JsonPropertyName("width_in")]
    public decimal? Width { get; init; }

    [JsonPropertyName("depth_in")]
    public decimal? Depth { get; init; }

    [JsonPropertyName("total_weight_oz")]
    public decimal? Weight { get; init; }
}
