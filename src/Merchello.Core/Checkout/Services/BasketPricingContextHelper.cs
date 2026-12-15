using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Markets.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Resolves basket-level <see cref="Basket.MarketId"/> and <see cref="Basket.PricesIncludeTax"/>
/// deterministically across all resolved product line items regardless of line-item iteration order (S03-06).
/// </summary>
internal static class BasketPricingContextHelper
{
    public static void ApplyDeterministicBasketContext(
        Basket basket,
        IReadOnlyCollection<ResolvedProductPrice> resolvedItems,
        bool storePricesIncludeTax,
        bool allowExplicitCountryReset)
    {
        if (resolvedItems.Count == 0)
        {
            return;
        }

        // All items share the same country/market; pick non-null MarketId deterministically (lowest Guid if ever mixed).
        var resolvedMarketId = resolvedItems
            .Where(r => r.MarketId.HasValue && r.MarketId.Value != Guid.Empty)
            .Select(r => r.MarketId!.Value)
            .OrderBy(id => id)
            .Select(id => (Guid?)id)
            .FirstOrDefault();

        var hasMarketOrPriceList = resolvedMarketId.HasValue || resolvedItems.Any(r => r.PriceListId.HasValue);

        if (!hasMarketOrPriceList)
        {
            if (allowExplicitCountryReset)
            {
                basket.MarketId = null;
                basket.PricesIncludeTax = storePricesIncludeTax;
                var protectedData = basket.GetProtectedExtendedData();
                if (protectedData.Remove(Constants.ExtendedDataKeys.PricesIncludeTaxOverride))
                {
                    basket.SetProtectedExtendedData(protectedData);
                }
            }

            return;
        }

        // Determine baseline tax inclusivity from non-PriceList items (Market/Store default) or store default.
        var baselineItem = resolvedItems
            .Where(r => !r.PriceListId.HasValue)
            .OrderBy(r => GetSourceRank(r.Source))
            .FirstOrDefault();
        var baselinePricesIncludeTax = baselineItem?.PricesIncludeTax ?? storePricesIncludeTax;

        // Group items that matched a PriceList or Market by precedence rank so higher-precedence tiers
        // (e.g., MemberTierPriceList > MarketPriceList > MarketFormula) take priority deterministically.
        // If two items within the highest matching tier disagree (true vs. false), tie-break deterministically
        // to the basket baseline (Market/Store default) instead of depending on line-item order.
        var prioritizedItems = resolvedItems
            .Where(r => r.PriceListId.HasValue || r.MarketId.HasValue)
            .ToList();

        var bestRank = prioritizedItems.Min(r => GetSourceRank(r.Source));
        var topTierFlags = prioritizedItems
            .Where(r => GetSourceRank(r.Source) == bestRank)
            .Select(r => r.PricesIncludeTax)
            .Distinct()
            .ToList();

        var effectivePricesIncludeTax = topTierFlags.Count == 1
            ? topTierFlags[0]
            : baselinePricesIncludeTax;

        basket.MarketId = resolvedMarketId;
        basket.PricesIncludeTax = effectivePricesIncludeTax;
        var updatedProtected = basket.GetProtectedExtendedData();
        updatedProtected[Constants.ExtendedDataKeys.PricesIncludeTaxOverride] = effectivePricesIncludeTax ? "true" : "false";
        basket.SetProtectedExtendedData(updatedProtected);
    }

    private static int GetSourceRank(string? source)
    {
        if (string.Equals(source, "MemberTierPriceList", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (string.Equals(source, "MarketPriceList", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (string.Equals(source, "MarketFormula", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return 4;
    }
}
