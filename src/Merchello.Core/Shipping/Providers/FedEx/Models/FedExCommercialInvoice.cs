using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Commercial invoice metadata for FedEx international rate requests.
/// </summary>
public class FedExCommercialInvoice
{
    [JsonPropertyName("shipmentPurpose")]
    public string ShipmentPurpose { get; set; } = "SOLD";
}
