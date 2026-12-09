using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Discounts.Models;

/// <summary>
/// Spend or item-quantity bracket for tiered/volume discounts (e.g., Spend $50 -> 10% off, Spend $100 -> 20% off).
/// </summary>
public class DiscountTier
{
    /// <summary>
    /// Minimum qualifying spend (in store currency) or item quantity depending on Discount.RequirementType.
    /// </summary>
    public decimal MinThreshold { get; set; }

    /// <summary>
    /// Optional exclusive upper threshold (null = unbounded).
    /// </summary>
    public decimal? MaxThreshold { get; set; }

    /// <summary>
    /// Reward value type for this tier (FixedAmount or Percentage).
    /// </summary>
    public DiscountValueType ValueType { get; set; } = DiscountValueType.Percentage;

    /// <summary>
    /// Reward amount or percentage for this tier.
    /// </summary>
    public decimal Value { get; set; }
}
