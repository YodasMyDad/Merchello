using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Providers;

/// <summary>
/// Snapshot of an order-value shipping rate tier for provider evaluation.
/// </summary>
public class ShippingPriceTierSnapshot
{
    public string CountryCode { get; init; } = "*";
    public string? RegionCode { get; init; }
    public decimal MinOrderTotal { get; init; }
    public decimal? MaxOrderTotal { get; init; }
    public ShippingPriceTierRateMode RateMode { get; init; } = ShippingPriceTierRateMode.FixedPerOrder;
    public decimal Rate { get; init; }
    public bool IncludeTaxInThreshold { get; init; }
}
