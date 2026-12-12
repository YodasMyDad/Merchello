using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Services.Parameters;

/// <summary>
/// Parameter object for centralized flat-rate shipping cost evaluation including
/// base destination cost, weight tiers, order-value price tiers, quantity tiers, and postcode rules.
/// </summary>
public class ShippingCostCalculationParameters
{
    public required ShippingOption ShippingOption { get; init; }

    public required string CountryCode { get; init; }

    public string? RegionCode { get; init; }

    public decimal? WeightKg { get; init; }

    public string? PostalCode { get; init; }

    /// <summary>
    /// Qualifying order/group subtotal in store currency (excluding tax) for price-tier evaluation.
    /// </summary>
    public decimal? OrderSubTotal { get; init; }

    /// <summary>
    /// Qualifying order/group tax in store currency (added to threshold when tier.IncludeTaxInThreshold is true).
    /// </summary>
    public decimal? OrderTax { get; init; }

    /// <summary>
    /// Total qualifying shippable item quantity for quantity-tier evaluation.
    /// </summary>
    public int? ItemQuantity { get; init; }

    /// <summary>
    /// Optional store currency code (ISO 4217) used to round percentage-based price tiers
    /// without relying on HttpContext-bound runtime settings lookups.
    /// </summary>
    public string? CurrencyCode { get; init; }
}
