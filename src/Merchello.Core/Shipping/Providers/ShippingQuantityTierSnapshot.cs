using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Providers;

/// <summary>
/// Snapshot of an item-quantity shipping rate tier for provider evaluation.
/// </summary>
public class ShippingQuantityTierSnapshot
{
    public string CountryCode { get; init; } = "*";
    public string? RegionCode { get; init; }
    public int MinQuantity { get; init; }
    public int? MaxQuantity { get; init; }
    public ShippingQuantityTierRateMode RateMode { get; init; } = ShippingQuantityTierRateMode.FixedPerOrder;
    public decimal Rate { get; init; }
}
