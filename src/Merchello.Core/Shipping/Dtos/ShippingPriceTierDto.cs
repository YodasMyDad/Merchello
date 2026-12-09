using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Dtos;

public class ShippingPriceTierDto
{
    public Guid Id { get; set; }
    public string CountryCode { get; set; } = "*";
    public string? RegionCode { get; set; }
    public decimal MinOrderTotal { get; set; }
    public decimal? MaxOrderTotal { get; set; }
    public ShippingPriceTierRateMode RateMode { get; set; } = ShippingPriceTierRateMode.FixedPerOrder;
    public decimal Rate { get; set; }
    public bool IncludeTaxInThreshold { get; set; }
    public string DisplayLocation { get; set; } = string.Empty;
}
