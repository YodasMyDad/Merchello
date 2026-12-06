using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Customer details container holding shipper and receiver addresses for DHL Express MyDHL API.
/// </summary>
public class DhlCustomerDetails
{
    [JsonPropertyName("shipperDetails")]
    public DhlCustomerAddress ShipperDetails { get; set; } = null!;

    [JsonPropertyName("receiverDetails")]
    public DhlCustomerAddress ReceiverDetails { get; set; } = null!;
}
