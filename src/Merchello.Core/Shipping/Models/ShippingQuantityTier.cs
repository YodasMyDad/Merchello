using System.Text.Json.Serialization;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Shipping.Models;

/// <summary>
/// Item-quantity based shipping rate tier for a flat-rate shipping option.
/// </summary>
public class ShippingQuantityTier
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
    /// Minimum item quantity (inclusive).
    /// </summary>
    public int MinQuantity { get; set; }

    /// <summary>
    /// Optional maximum item quantity (exclusive). Null means unlimited.
    /// </summary>
    public int? MaxQuantity { get; set; }

    /// <summary>
    /// Whether Rate is a fixed per-order cost or multiplied per item.
    /// </summary>
    public ShippingQuantityTierRateMode RateMode { get; set; } = ShippingQuantityTierRateMode.FixedPerOrder;

    /// <summary>
    /// Rate value in store currency.
    /// </summary>
    public decimal Rate { get; set; }

    public DateTime CreateDate { get; set; } = DateTime.UtcNow;

    public DateTime UpdateDate { get; set; } = DateTime.UtcNow;
}
