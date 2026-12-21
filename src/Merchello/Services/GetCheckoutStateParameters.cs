using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Payments.Dtos;

namespace Merchello.Services;

/// <summary>
/// Parameters for assembling the canonical checkout state snapshot.
/// </summary>
public class GetCheckoutStateParameters
{
    /// <summary>
    /// Optional already-calculated basket from page initialization (preserves transient in-memory fields
    /// such as <see cref="Basket.EffectiveShippingTaxRate"/> and avoids a duplicate database read on SSR).
    /// </summary>
    public Basket? PrecomputedBasket { get; set; }

    /// <summary>
    /// Optional shipping country code override for non-mutating shipping group preview.
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Optional shipping state/region code override paired with CountryCode.
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// Optional postal code override for postcode rule evaluation.
    /// </summary>
    public string? PostalCode { get; set; }

    /// <summary>
    /// Whether to include payment methods, saved payment methods, and express wallet config.
    /// </summary>
    public bool IncludePaymentOptions { get; set; } = true;

    /// <summary>
    /// Whether to include checkout upsell suggestions.
    /// </summary>
    public bool IncludeUpsells { get; set; } = true;

    /// <summary>
    /// Optional precomputed shipping groups from page initialization to avoid duplicate carrier quotes on SSR.
    /// </summary>
    public List<ShippingGroupDto>? PrecomputedShippingGroups { get; set; }

    /// <summary>
    /// Optional precomputed Click &amp; Collect pickup locations from page initialization.
    /// </summary>
    public List<CheckoutShippingOptionDto>? PrecomputedPickupLocations { get; set; }

    /// <summary>
    /// Optional precomputed express checkout config from page initialization.
    /// </summary>
    public ExpressCheckoutConfigDto? PrecomputedExpressConfig { get; set; }

    /// <summary>
    /// Optional precomputed digital-products check from page initialization.
    /// </summary>
    public bool? PrecomputedHasDigitalProducts { get; set; }

    /// <summary>
    /// Optional precomputed active code discounts flag from page initialization.
    /// </summary>
    public bool? PrecomputedHasActiveCodeDiscounts { get; set; }

    /// <summary>
    /// Optional precomputed address lookup client config from page initialization.
    /// </summary>
    public AddressLookupClientConfigDto? PrecomputedAddressLookupConfig { get; set; }
}
