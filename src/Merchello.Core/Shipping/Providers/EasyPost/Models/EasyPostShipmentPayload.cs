using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Single-parcel shipment body for EasyPost POST /v2/shipments.
/// </summary>
public class EasyPostShipmentPayload
{
    [JsonPropertyName("to_address")]
    public EasyPostAddress ToAddress { get; set; } = null!;

    [JsonPropertyName("from_address")]
    public EasyPostAddress FromAddress { get; set; } = null!;

    [JsonPropertyName("parcel")]
    public EasyPostParcel Parcel { get; set; } = null!;

    [JsonPropertyName("carrier_accounts")]
    public List<string>? CarrierAccounts { get; set; }

    [JsonPropertyName("options")]
    public EasyPostShipmentOptions? Options { get; set; }
}
