using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Delivery transit and estimated arrival metadata returned by DHL Express MyDHL API.
/// </summary>
public class DhlDeliveryCapabilities
{
    [JsonPropertyName("totalTransitDays")]
    public int? TotalTransitDays { get; set; }

    [JsonPropertyName("estimatedDeliveryDateAndTime")]
    public string? EstimatedDeliveryDateAndTime { get; set; }
}
