using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Dtos;

public class ShippingQuantityTierDto
{
    public Guid Id { get; set; }
    public string CountryCode { get; set; } = "*";
    public string? RegionCode { get; set; }
    public int MinQuantity { get; set; }
    public int? MaxQuantity { get; set; }
    public ShippingQuantityTierRateMode RateMode { get; set; } = ShippingQuantityTierRateMode.FixedPerOrder;
    public decimal Rate { get; set; }
    public string DisplayLocation { get; set; } = string.Empty;
}
