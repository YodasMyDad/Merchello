using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Dtos;

public class CreateShippingQuantityTierDto
{
    public required string CountryCode { get; set; }
    public string? RegionCode { get; set; }
    public int MinQuantity { get; set; }
    public int? MaxQuantity { get; set; }
    public ShippingQuantityTierRateMode RateMode { get; set; } = ShippingQuantityTierRateMode.FixedPerOrder;
    public decimal Rate { get; set; }
}
