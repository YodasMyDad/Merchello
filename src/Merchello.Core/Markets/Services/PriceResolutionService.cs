using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;

namespace Merchello.Core.Markets.Services;

/// <summary>
/// Single source of truth for product unit price resolution across:
/// 1) CustomerSegment / Umbraco MemberGroup Price List overrides,
/// 2) Active Market fixed multi-currency Price List overrides,
/// 3) Active Market percentage adjustment + FX + psychological rounding rule,
/// 4) Fallback live FX conversion (<see cref="ICurrencyConversionService"/>).
/// </summary>
public class PriceResolutionService(
    IMarketService marketService,
    IPriceListService priceListService,
    IExchangeRateCache exchangeRateCache,
    ICurrencyConversionService currencyConversionService,
    ICurrencyService currencyService) : IPriceResolutionService
{
    public async Task<ResolvedProductPrice> ResolveProductPriceAsync(
        PriceResolutionRequest request,
        CancellationToken ct = default)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(request.StoreCurrencyCode)
            ? "USD"
            : request.StoreCurrencyCode.Trim().ToUpperInvariant();
        var targetCurrency = string.IsNullOrWhiteSpace(request.TargetCurrencyCode)
            ? storeCurrency
            : request.TargetCurrencyCode.Trim().ToUpperInvariant();
        var qty = Math.Max(1, request.Quantity);
        var nowUtc = DateTime.UtcNow;

        // Resolve active Market (explicit MarketId or country lookup); discard inactive markets.
        Market? market = null;
        if (request.MarketId.HasValue && request.MarketId.Value != Guid.Empty)
        {
            market = await marketService.GetMarketByIdAsync(request.MarketId.Value, ct);
            if (market is { IsActive: false })
            {
                market = null;
            }
        }

        if (market == null && !string.IsNullOrWhiteSpace(request.CountryCode))
        {
            market = await marketService.ResolveMarketForCountryAsync(request.CountryCode, ct);
        }

        var activePriceLists = (await priceListService.GetPriceListsAsync(includeInactive: false, ct))
            .Where(pl =>
                (!pl.StartsAtUtc.HasValue || pl.StartsAtUtc.Value <= nowUtc) &&
                (!pl.EndsAtUtc.HasValue || pl.EndsAtUtc.Value >= nowUtc))
            .OrderBy(pl => pl.Priority)
            .ThenBy(pl => pl.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 1. Authenticated member's CustomerSegment or Umbraco MemberGroup Price List
        var hasSegmentOrMemberContext =
            (request.CustomerSegmentIds != null && request.CustomerSegmentIds.Count > 0) ||
            (request.MemberGroupKeys != null && request.MemberGroupKeys.Count > 0) ||
            (request.MemberGroupNames != null && request.MemberGroupNames.Count > 0);

        if (hasSegmentOrMemberContext && activePriceLists.Count > 0)
        {
            var memberLists = activePriceLists.Where(pl => pl.Assignments.Any(a =>
                (a.AssignmentType == PriceListAssignmentType.CustomerSegment &&
                 a.CustomerSegmentId.HasValue &&
                 request.CustomerSegmentIds != null &&
                 request.CustomerSegmentIds.Contains(a.CustomerSegmentId.Value)) ||
                (a.AssignmentType == PriceListAssignmentType.MemberGroup &&
                 ((a.MemberGroupKey.HasValue && request.MemberGroupKeys != null && request.MemberGroupKeys.Contains(a.MemberGroupKey.Value)) ||
                  (!string.IsNullOrWhiteSpace(a.MemberGroupName) && request.MemberGroupNames != null &&
                   request.MemberGroupNames.Any(n => string.Equals(n, a.MemberGroupName, StringComparison.OrdinalIgnoreCase)))))));

            var memberMatch = FindBestEntry(memberLists, request.ProductId, targetCurrency, qty);
            if (memberMatch.Entry != null && memberMatch.PriceList != null)
            {
                return BuildFixedResult(
                    memberMatch.PriceList,
                    memberMatch.Entry,
                    market,
                    request.StorePricesIncludeTax,
                    source: "MemberTierPriceList");
            }
        }

        // 2. Active Market fixed Price List override for (ProductId, TargetCurrencyCode)
        if (market != null && activePriceLists.Count > 0)
        {
            var marketLists = activePriceLists.Where(pl => pl.Assignments.Any(a =>
                a.AssignmentType == PriceListAssignmentType.Market &&
                a.MarketId == market.Id));

            var marketMatch = FindBestEntry(marketLists, request.ProductId, targetCurrency, qty);
            if (marketMatch.Entry != null && marketMatch.PriceList != null)
            {
                return BuildFixedResult(
                    marketMatch.PriceList,
                    marketMatch.Entry,
                    market,
                    request.StorePricesIncludeTax,
                    source: "MarketPriceList");
            }
        }

        // Fetch store -> target FX rate for dynamic pricing / fallback
        decimal exchangeRate = 1m;
        if (!string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var fetchedRate = await exchangeRateCache.GetRateAsync(storeCurrency, targetCurrency, ct);
            if (fetchedRate.HasValue && fetchedRate.Value > 0m)
            {
                exchangeRate = fetchedRate.Value;
            }
            else
            {
                targetCurrency = storeCurrency;
            }
        }

        var effectivePricesIncludeTax = market?.PricesIncludeTax ?? request.StorePricesIncludeTax;

        // 3. Active Market percentage adjustment + FX + psychological rounding rule
        if (market != null && (market.PercentageAdjustment != 0m || market.RoundingRule != MarketRoundingRule.None))
        {
            var adjustedBase = request.BasePriceInStoreCurrency * (1m + (market.PercentageAdjustment / 100m));
            var converted = adjustedBase * exchangeRate;
            var rounded = ApplyRoundingRule(converted, market.RoundingRule, targetCurrency);

            decimal? roundedCompareAt = null;
            if (request.CompareAtPriceInStoreCurrency.HasValue)
            {
                var adjustedCompare = request.CompareAtPriceInStoreCurrency.Value * (1m + (market.PercentageAdjustment / 100m));
                roundedCompareAt = ApplyRoundingRule(adjustedCompare * exchangeRate, market.RoundingRule, targetCurrency);
            }

            return new ResolvedProductPrice
            {
                UnitPrice = Math.Max(0m, rounded),
                CompareAtPrice = roundedCompareAt,
                CurrencyCode = targetCurrency,
                IsFixedPresentmentOverride = market.RoundingRule != MarketRoundingRule.None || market.PercentageAdjustment != 0m,
                MarketId = market.Id,
                PricesIncludeTax = effectivePricesIncludeTax,
                Source = "MarketFormula"
            };
        }

        // 4. Fallback to existing live FX conversion (100% backward-compatible!)
        var livePrice = currencyConversionService.Convert(request.BasePriceInStoreCurrency, exchangeRate, targetCurrency);
        var liveCompareAt = request.CompareAtPriceInStoreCurrency.HasValue
            ? currencyConversionService.Convert(request.CompareAtPriceInStoreCurrency.Value, exchangeRate, targetCurrency)
            : (decimal?)null;

        return new ResolvedProductPrice
        {
            UnitPrice = livePrice,
            CompareAtPrice = liveCompareAt,
            CurrencyCode = targetCurrency,
            IsFixedPresentmentOverride = false,
            MarketId = market?.Id,
            PricesIncludeTax = effectivePricesIncludeTax,
            Source = "LiveExchangeRate"
        };
    }

    public decimal ApplyRoundingRule(decimal amount, MarketRoundingRule roundingRule, string currencyCode)
    {
        if (amount <= 0m)
        {
            return 0m;
        }

        var currencyInfo = currencyService.GetCurrency(currencyCode);
        if (currencyInfo.DecimalPlaces == 0)
        {
            return currencyService.Round(amount, currencyCode);
        }

        return roundingRule switch
        {
            MarketRoundingRule.NearestWhole => Math.Round(amount, 0, MidpointRounding.AwayFromZero),
            MarketRoundingRule.Dot99 => ApplyEndingCents(amount, 0.99m),
            MarketRoundingRule.Dot95 => ApplyEndingCents(amount, 0.95m),
            _ => currencyService.Round(amount, currencyCode)
        };
    }

    private static decimal ApplyEndingCents(decimal amount, decimal cents)
    {
        var whole = Math.Floor(amount);
        var candidate = whole + cents;
        if (candidate < amount && (amount - candidate) > 0.50m)
        {
            return whole + 1m + cents;
        }

        return candidate;
    }

    private static (PriceList? PriceList, PriceListEntry? Entry) FindBestEntry(
        IEnumerable<PriceList> candidates,
        Guid productId,
        string targetCurrency,
        int quantity)
    {
        foreach (var priceList in candidates)
        {
            var entry = priceList.Entries
                .Where(e =>
                    e.ProductId == productId &&
                    string.Equals(e.CurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase) &&
                    e.MinQuantity <= quantity)
                .OrderByDescending(e => e.MinQuantity)
                .FirstOrDefault();

            if (entry != null)
            {
                return (priceList, entry);
            }
        }

        return (null, null);
    }

    private ResolvedProductPrice BuildFixedResult(
        PriceList priceList,
        PriceListEntry entry,
        Market? market,
        bool storePricesIncludeTax,
        string source) =>
        new()
        {
            UnitPrice = currencyService.Round(entry.Price, entry.CurrencyCode),
            CompareAtPrice = entry.CompareAtPrice.HasValue
                ? currencyService.Round(entry.CompareAtPrice.Value, entry.CurrencyCode)
                : null,
            CurrencyCode = entry.CurrencyCode,
            IsFixedPresentmentOverride = true,
            PriceListId = priceList.Id,
            MarketId = market?.Id,
            PricesIncludeTax = entry.PricesIncludeTax ?? priceList.PricesIncludeTax ?? market?.PricesIncludeTax ?? storePricesIncludeTax,
            Source = source
        };
}
