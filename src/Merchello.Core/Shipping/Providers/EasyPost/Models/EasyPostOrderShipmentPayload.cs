using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Individual parcel shipment entry inside an EasyPost multi-parcel order.
/// </summary>
public class EasyPostOrderShipmentPayload
{
    [JsonPropertyName("parcel")]
    public EasyPostParcel Parcel { get; set; } = null!;

    [JsonPropertyName("options")]
    public EasyPostShipmentOptions? Options { get; set; }
}
