using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Optional shipment options sent with EasyPost API v2 rate requests.
/// </summary>
public class EasyPostShipmentOptions
{
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }
}
