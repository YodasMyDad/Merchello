using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services.Interfaces;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Single source of truth for shipping option destination eligibility checks.
/// </summary>
public class ShippingOptionEligibilityService(
    IShippingCostResolver shippingCostResolver,
    IPostcodeMatcher? postcodeMatcher = null) : IShippingOptionEligibilityService
{
    private readonly IPostcodeMatcher _postcodeMatcher = postcodeMatcher ?? new PostcodeMatcher();
    public IReadOnlyList<EligibleShippingOption> GetEligibleOptions(
        IEnumerable<ShippingOption> shippingOptions,
        string countryCode,
        string? regionCode = null,
        IReadOnlySet<string>? enabledProviderKeys = null,
        IReadOnlyDictionary<string, bool>? usesLiveRatesLookup = null,
        string? postalCode = null)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return [];
        }

        var eligible = new List<EligibleShippingOption>();

        foreach (var option in shippingOptions)
        {
            if (!option.IsEnabled)
            {
                continue;
            }

            // Optional provider enablement filter (flat-rate is always available).
            if (enabledProviderKeys != null &&
                !string.Equals(option.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase) &&
                !enabledProviderKeys.Contains(option.ProviderKey))
            {
                continue;
            }

            if (option.IsDestinationExcluded(countryCode, regionCode))
            {
                continue;
            }

            // Guard against options whose warehouse cannot serve this destination.
            if (option.Warehouse != null && !option.Warehouse.CanServeRegion(countryCode, regionCode))
            {
                continue;
            }

            // Evaluate postcode block rules BEFORE provisional tier eligibility so blocked postcodes
            // can never slip through when PriceTiers or QuantityTiers exist (H24).
            if (!string.IsNullOrWhiteSpace(postalCode) && option.PostcodeRules.Count > 0)
            {
                var ruleSnapshots = option.PostcodeRules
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
                    continue;
                }
            }

            var usesLiveRates = usesLiveRatesLookup?.GetValueOrDefault(option.ProviderKey, false) ?? false;
            var cost = shippingCostResolver.GetTotalShippingCost(option, countryCode, regionCode, postalCode: postalCode);

            // Local-rate options require a resolved destination cost OR a price/quantity tier covering this destination.
            if (!usesLiveRates && !cost.HasValue)
            {
                if (HasTierMatchingDestination(option, countryCode, regionCode))
                {
                    // Provisional eligibility — exact tier rate is evaluated once group subtotal/quantity are known.
                    cost = 0m;
                }
                else
                {
                    continue;
                }
            }

            eligible.Add(new EligibleShippingOption
            {
                Option = option,
                Cost = cost,
                UsesLiveRates = usesLiveRates
            });
        }

        return eligible;
    }

    private static bool HasTierMatchingDestination(ShippingOption option, string countryCode, string? regionCode)
    {
        return option.PriceTiers.Any(t => MatchesLocation(t.CountryCode, t.RegionCode, countryCode, regionCode)) ||
               option.QuantityTiers.Any(t => MatchesLocation(t.CountryCode, t.RegionCode, countryCode, regionCode));
    }

    private static bool MatchesLocation(string tierCountry, string? tierRegion, string countryCode, string? regionCode)
    {
        if (tierCountry == "*")
        {
            return true;
        }

        if (!string.Equals(tierCountry, countryCode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(tierRegion))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(regionCode) &&
               string.Equals(tierRegion, regionCode, StringComparison.OrdinalIgnoreCase);
    }
}
