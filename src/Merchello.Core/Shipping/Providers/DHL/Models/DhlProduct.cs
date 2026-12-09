using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Rated product option returned by DHL Express MyDHL API.
/// </summary>
public class DhlProduct
{
    [JsonPropertyName("productName")]
    public string? ProductName { get; set; }

    [JsonPropertyName("productCode")]
    public string? ProductCode { get; set; }

    [JsonPropertyName("totalPrice")]
    public List<DhlTotalPrice>? TotalPrice { get; set; }

    [JsonPropertyName("totalPriceBreakdown")]
    public List<DhlTotalPriceBreakdown>? TotalPriceBreakdown { get; set; }

    [JsonPropertyName("deliveryCapabilities")]
    public DhlDeliveryCapabilities? DeliveryCapabilities { get; set; }
}
