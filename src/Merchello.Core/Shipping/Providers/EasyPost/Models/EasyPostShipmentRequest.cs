using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Root request wrapper for EasyPost POST /v2/shipments.
/// </summary>
public class EasyPostShipmentRequest
{
    [JsonPropertyName("shipment")]
    public EasyPostShipmentPayload Shipment { get; set; } = null!;
}
