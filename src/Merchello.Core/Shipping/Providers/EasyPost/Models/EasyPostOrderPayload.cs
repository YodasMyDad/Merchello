using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Multi-parcel order body for EasyPost POST /v2/orders.
/// </summary>
public class EasyPostOrderPayload
{
    [JsonPropertyName("to_address")]
    public EasyPostAddress ToAddress { get; set; } = null!;

    [JsonPropertyName("from_address")]
    public EasyPostAddress FromAddress { get; set; } = null!;

    [JsonPropertyName("shipments")]
    public List<EasyPostOrderShipmentPayload> Shipments { get; set; } = [];

    [JsonPropertyName("carrier_accounts")]
    public List<EasyPostCarrierAccountReference>? CarrierAccounts { get; set; }
}
