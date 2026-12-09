using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Nested shipment item returned inside an EasyPost multi-parcel order response,
/// used to surface carrier diagnostic messages when top-level order rates are empty.
/// </summary>
public class EasyPostOrderShipmentResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("messages")]
    public List<EasyPostMessage>? Messages { get; set; }
}
