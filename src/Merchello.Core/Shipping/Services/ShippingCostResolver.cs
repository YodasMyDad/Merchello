using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services.Interfaces;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Centralized shipping cost resolution with consistent priority matching.
/// This is the single source of truth for shipping cost lookup logic.
/// </summary>
public class ShippingCostResolver(IPostcodeMatcher? postcodeMatcher = null) : IShippingCostResolver
{
    private readonly IPostcodeMatcher _postcodeMatcher = postcodeMatcher ?? new PostcodeMatcher();
    /// <inheritdoc />
    public decimal? ResolveBaseCost(
        IReadOnlyCollection<ShippingCost> costs,
        string countryCode,
        string? regionCode,
        decimal? fixedCostFallback = null)
    {
        if (costs.Count == 0)
        {
            return fixedCostFallback;
        }

        var normalizedCountry = countryCode.ToUpperInvariant();
        var normalizedState = regionCode?.ToUpperInvariant();

        // Priority 1: Exact state match (country + state)
        if (!string.IsNullOrWhiteSpace(normalizedState))
        {
            var stateMatch = costs.FirstOrDefault(c =>
                string.Equals(c.CountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.RegionCode, normalizedState, StringComparison.OrdinalIgnoreCase));

            if (stateMatch != null)
            {
                return stateMatch.Cost;
            }
        }

        // Priority 2: Country-level cost (country with no state)
        var countryMatch = costs.FirstOrDefault(c =>
            string.Equals(c.CountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(c.RegionCode));

        if (countryMatch != null)
        {
            return countryMatch.Cost;
        }

        // Priority 3: Universal fallback (*)
        var universalMatch = costs.FirstOrDefault(c =>
            c.CountryCode == "*" &&
            string.IsNullOrEmpty(c.RegionCode));

        if (universalMatch != null)
        {
            return universalMatch.Cost;
        }

        // Priority 4: Fixed cost fallback
        return fixedCostFallback;
    }

    /// <inheritdoc />
    public decimal ResolveWeightTierSurcharge(
        IReadOnlyCollection<ShippingWeightTier> tiers,
        decimal weightKg,
        string countryCode,
        string? regionCode)
    {
        if (tiers.Count == 0 || weightKg <= 0)
        {
            return 0;
        }

        var normalizedCountry = countryCode.ToUpperInvariant();
        var normalizedState = regionCode?.ToUpperInvariant();

        ShippingWeightTier? matchingTier = null;
        var matchPriority = 0;

        foreach (var tier in tiers)
        {
            // Check weight range (min inclusive, max exclusive)
            if (weightKg < tier.MinWeightKg)
            {
                continue;
            }

            if (tier.MaxWeightKg.HasValue && weightKg >= tier.MaxWeightKg.Value)
            {
                continue;
            }

            // Determine match priority
            var priority = GetLocationMatchPriority(
                tier.CountryCode,
                tier.RegionCode,
                normalizedCountry,
                normalizedState);

            if (priority <= 0)
            {
                continue;
            }

            if (priority > matchPriority ||
                (priority == matchPriority && matchingTier != null && IsMoreSpecificWeightTier(tier, matchingTier)))
            {
                matchingTier = tier;
                matchPriority = priority;
            }
        }

        return matchingTier?.Surcharge ?? 0;
    }

    /// <summary>
    /// Deterministic tie-breaker when overlapping weight tiers exist at the same location priority:
    /// prefers narrower weight span (bounded over unbounded), then higher MinWeightKg, then higher Surcharge.
    /// </summary>
    private static bool IsMoreSpecificWeightTier(ShippingWeightTier candidate, ShippingWeightTier current)
    {
        var candidateSpan = candidate.MaxWeightKg.HasValue
            ? candidate.MaxWeightKg.Value - candidate.MinWeightKg
            : decimal.MaxValue;
        var currentSpan = current.MaxWeightKg.HasValue
            ? current.MaxWeightKg.Value - current.MinWeightKg
            : decimal.MaxValue;

        if (candidateSpan != currentSpan)
        {
            return candidateSpan < currentSpan;
        }

        if (candidate.MinWeightKg != current.MinWeightKg)
        {
            return candidate.MinWeightKg > current.MinWeightKg;
        }

        return candidate.Surcharge > current.Surcharge;
    }

    /// <inheritdoc />
    public decimal? GetTotalShippingCost(
        ShippingOption shippingOption,
        string countryCode,
        string? regionCode,
        decimal? weightKg = null,
        string? postalCode = null)
    {
        if (shippingOption.IsDestinationExcluded(countryCode, regionCode))
        {
            return null;
        }

        // Evaluate postcode block/surcharge rules when postal code is supplied
        var postcodeSurcharge = 0m;
        if (!string.IsNullOrWhiteSpace(postalCode))
        {
            var postcodeRules = shippingOption.PostcodeRules;
            if (postcodeRules.Count > 0)
            {
                var ruleSnapshots = postcodeRules
                    .Select(r => new ShippingPostcodeRuleSnapshot
                    {
                        CountryCode = r.CountryCode,
                        Pattern = r.Pattern,
                        MatchType = r.MatchType,
                        Action = r.Action,
                        Surcharge = r.Surcharge
                    })
                    .ToList();

                var postcodeResult = _postcodeMatcher.EvaluateRules(postalCode, countryCode, ruleSnapshots);
                if (postcodeResult.IsBlocked)
                {
                    return null;
                }

                postcodeSurcharge = postcodeResult.Surcharge;
            }
        }

        var costs = shippingOption.ShippingCosts.ToList();
        var fixedCostFallback = shippingOption.FixedCost;
        // Only default to 0 when a flat-rate option has neither FixedCost nor any destination-specific ShippingCosts.
        // When explicit ShippingCosts exist and FixedCost is null, unlisted countries must return null (ineligible).
        if (IsFlatRateProvider(shippingOption.ProviderKey) && !fixedCostFallback.HasValue && costs.Count == 0)
        {
            fixedCostFallback = 0m;
        }

        var baseCost = ResolveBaseCost(
            costs,
            countryCode,
            regionCode,
            fixedCostFallback);

        if (baseCost == null)
        {
            return null;
        }

        var total = baseCost.Value + postcodeSurcharge;

        // Add weight tier surcharge if applicable
        if (weightKg.HasValue && weightKg.Value > 0)
        {
            var tiers = shippingOption.WeightTiers.ToList();
            var surcharge = ResolveWeightTierSurcharge(tiers, weightKg.Value, countryCode, regionCode);
            total += surcharge;
        }

        return total;
    }

    /// <summary>
    /// Gets the location match priority for a tier/cost.
    /// Higher value = higher priority.
    /// </summary>
    private static int GetLocationMatchPriority(
        string tierCountryCode,
        string? tierStateCode,
        string normalizedCountry,
        string? normalizedState)
    {
        // Universal match (*)
        if (tierCountryCode == "*")
        {
            return 1;
        }

        // Country must match for priorities 2 and 3
        if (!string.Equals(tierCountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        // Country-only match
        if (string.IsNullOrEmpty(tierStateCode))
        {
            return 2;
        }

        // State match (highest priority)
        if (!string.IsNullOrEmpty(normalizedState) &&
            string.Equals(tierStateCode, normalizedState, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return 0;
    }

    private static bool IsFlatRateProvider(string? providerKey)
        => string.IsNullOrWhiteSpace(providerKey) ||
           string.Equals(providerKey, "flat-rate", StringComparison.OrdinalIgnoreCase);
}
