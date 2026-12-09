using System.Text.Json.Serialization;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Shipping.Models;

/// <summary>
/// Order-value based shipping rate tier for a flat-rate shipping option.
/// When matched by destination and order value, determines or overrides the shipping cost.
/// </summary>
public class ShippingPriceTier
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ShippingOptionId { get; set; }

    /// <summary>
    /// Country code (ISO 3166-1 alpha-2) or "*" for universal default.
    /// </summary>
    public string CountryCode { get; set; } = "*";

    /// <summary>
    /// Optional region/state code for more specific targeting.
    /// </summary>
    [JsonPropertyName("StateOrProvinceCode")]
    public string? RegionCode { get; set; }

    /// <summary>
    /// Minimum order value (inclusive) in store currency.
    /// </summary>
    public decimal MinOrderTotal { get; set; }

    /// <summary>
    /// Optional maximum order value (exclusive) in store currency. Null means unlimited.
    /// </summary>
    public decimal? MaxOrderTotal { get; set; }

    /// <summary>
    /// Whether Rate is a fixed per-order cost or percentage of subtotal.
    /// </summary>
    public ShippingPriceTierRateMode RateMode { get; set; } = ShippingPriceTierRateMode.FixedPerOrder;

    /// <summary>
    /// Rate value (fixed currency amount when FixedPerOrder, or percentage e.g. 5.0 when PercentageOfSubtotal).
    /// </summary>
    public decimal Rate { get; set; }

    /// <summary>
    /// Whether tax is included when comparing against MinOrderTotal / MaxOrderTotal thresholds.
    /// </summary>
    public bool IncludeTaxInThreshold { get; set; }

    public DateTime CreateDate { get; set; } = DateTime.UtcNow;

    public DateTime UpdateDate { get; set; } = DateTime.UtcNow;
}
