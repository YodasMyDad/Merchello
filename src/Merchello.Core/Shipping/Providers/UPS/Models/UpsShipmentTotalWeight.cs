using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.UPS.Models;

/// <summary>
/// Total shipment weight container required by UPS Rating API for international Time-in-Transit requests.
/// </summary>
public class UpsShipmentTotalWeight
{
    [JsonPropertyName("UnitOfMeasurement")]
    public UpsUnitOfMeasurement UnitOfMeasurement { get; set; } = null!;

    [JsonPropertyName("Weight")]
    public string Weight { get; set; } = null!;
}
