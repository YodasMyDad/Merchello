using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Parameters;

namespace Merchello.Core.Shipping.Services.Interfaces;

/// <summary>
/// Centralized shipping cost resolution with consistent priority matching.
/// Priority: State > Country > Universal (*) > Fixed fallback.
/// </summary>
public interface IShippingCostResolver
{
    /// <summary>
    /// Resolves the base shipping cost for a destination with priority matching.
    /// Priority: State-specific > Country-level > Universal (*) > Fixed cost fallback.
    /// </summary>
    /// <param name="costs">Collection of shipping costs to search</param>
    /// <param name="countryCode">Destination country code (normalized to uppercase)</param>
    /// <param name="regionCode">Optional destination state/province code</param>
    /// <param name="fixedCostFallback">Fallback cost if no matching rule found</param>
    /// <returns>The resolved shipping cost, or null if no match and no fallback</returns>
    decimal? ResolveBaseCost(
        IReadOnlyCollection<ShippingCost> costs,
        string countryCode,
        string? regionCode,
        decimal? fixedCostFallback = null);

    /// <summary>
    /// Resolves the weight tier surcharge for a destination with priority matching.
    /// Priority: State-specific > Country-level > Universal (*).
    /// </summary>
    /// <param name="tiers">Collection of weight tiers to search</param>
    /// <param name="weightKg">Total weight in kilograms</param>
    /// <param name="countryCode">Destination country code</param>
    /// <param name="regionCode">Optional destination state/province code</param>
    /// <returns>The surcharge amount, or 0 if no matching tier</returns>
    decimal ResolveWeightTierSurcharge(
        IReadOnlyCollection<ShippingWeightTier> tiers,
        decimal weightKg,
        string countryCode,
        string? regionCode);

    /// <summary>
    /// Gets the total shipping cost including base cost, weight surcharge, and postcode rules.
    /// </summary>
    /// <param name="shippingOption">The shipping option with costs, weight tiers, and postcode rules</param>
    /// <param name="countryCode">Destination country code</param>
    /// <param name="regionCode">Optional destination state/province code</param>
    /// <param name="weightKg">Optional total weight in kilograms</param>
    /// <param name="postalCode">Optional destination postal/ZIP code for postcode block/surcharge evaluation</param>
    /// <returns>The total shipping cost, or null if excluded, postcode-blocked, or no base cost can be resolved</returns>
    decimal? GetTotalShippingCost(
        ShippingOption shippingOption,
        string countryCode,
        string? regionCode,
        decimal? weightKg = null,
        string? postalCode = null);

    /// <summary>
    /// Resolves a matching order-value price tier shipping rate for a destination with priority matching.
    /// Returns null when no price tier matches.
    /// </summary>
    decimal? ResolvePriceTierCost(
        IReadOnlyCollection<ShippingPriceTier> tiers,
        decimal orderSubTotal,
        decimal orderTax,
        string countryCode,
        string? regionCode) => null;

    /// <summary>
    /// Resolves a matching order-value price tier shipping rate for a destination with explicit
    /// currency rounding (for background/headless execution without HttpContext).
    /// Returns null when no price tier matches.
    /// </summary>
    decimal? ResolvePriceTierCost(
        IReadOnlyCollection<ShippingPriceTier> tiers,
        decimal orderSubTotal,
        decimal orderTax,
        string countryCode,
        string? regionCode,
        string? currencyCode) =>
        ResolvePriceTierCost(tiers, orderSubTotal, orderTax, countryCode, regionCode);

    /// <summary>
    /// Resolves a matching item-quantity tier shipping rate for a destination with priority matching.
    /// Returns null when no quantity tier matches.
    /// </summary>
    decimal? ResolveQuantityTierCost(
        IReadOnlyCollection<ShippingQuantityTier> tiers,
        int itemQuantity,
        string countryCode,
        string? regionCode) => null;

    /// <summary>
    /// Evaluates total flat-rate shipping cost using base cost, order-value price tiers,
    /// item-quantity tiers, weight tiers, and postcode rules.
    /// </summary>
    decimal? GetTotalShippingCost(ShippingCostCalculationParameters parameters) =>
        GetTotalShippingCost(
            parameters.ShippingOption,
            parameters.CountryCode,
            parameters.RegionCode,
            parameters.WeightKg,
            parameters.PostalCode);
}
