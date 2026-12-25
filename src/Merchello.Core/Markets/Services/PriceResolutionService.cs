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
        var (market, memberLists, marketLists) = await LoadPricingCandidatesAsync(request, ct);

        var fixedMatch = TryResolveFromPriceLists(
            memberLists,
            marketLists,
            request.ProductId,
            targetCurrency,
            qty,
            market,
            request.StorePricesIncludeTax);
        if (fixedMatch != null)
        {
            return fixedMatch;
        }

        // Fetch store -> target FX rate for dynamic pricing / fallback
        var (effectiveCurrency, exchangeRate) = await ResolveFallbackExchangeRateAsync(storeCurrency, targetCurrency, ct);
        return BuildDynamicOrFallbackResult(request, market, effectiveCurrency, exchangeRate);
    }

    public async Task<IReadOnlyList<ResolvedPriceTier>> ResolvePriceTiersAsync(
        PriceResolutionRequest request,
        CancellationToken ct = default)
    {
        if (request.ProductId == Guid.Empty)
        {
            return [];
        }

        var storeCurrency = string.IsNullOrWhiteSpace(request.StoreCurrencyCode)
            ? "USD"
            : request.StoreCurrencyCode.Trim().ToUpperInvariant();
        var targetCurrency = string.IsNullOrWhiteSpace(request.TargetCurrencyCode)
            ? storeCurrency
            : request.TargetCurrencyCode.Trim().ToUpperInvariant();

        var (market, memberLists, marketLists) = await LoadPricingCandidatesAsync(request, ct);
        if (memberLists.Count == 0 && marketLists.Count == 0)
        {
            return [];
        }

        (string EffectiveCurrency, decimal ExchangeRate)? fallbackFx = null;
        return await ResolvePriceTiersWithCandidatesAsync(
            request,
            storeCurrency,
            targetCurrency,
            market,
            memberLists,
            marketLists,
            async () =>
            {
                fallbackFx ??= await ResolveFallbackExchangeRateAsync(storeCurrency, targetCurrency, ct);
                return fallbackFx.Value;
            });
    }

    public async Task<Dictionary<Guid, ResolvedProductPriceWithTiers>> ResolveProductPricesWithTiersBatchAsync(
        IReadOnlyList<PriceResolutionRequest> requests,
        CancellationToken ct = default)
    {
        var results = new Dictionary<Guid, ResolvedProductPriceWithTiers>(requests.Count);
        if (requests.Count == 0)
        {
            return results;
        }

        var first = requests[0];
        var (market, memberLists, marketLists) = await LoadPricingCandidatesAsync(first, ct);
        IndexEntries(memberLists.Concat(marketLists), requests);
        var fallbackFxCache = new Dictionary<(string Store, string Target), (string EffectiveCurrency, decimal ExchangeRate)>();

        async Task<(string EffectiveCurrency, decimal ExchangeRate)> GetFallbackFxAsync(string storeCurr, string targetCurr)
        {
            var key = (storeCurr, targetCurr);
            if (!fallbackFxCache.TryGetValue(key, out var cached))
            {
                cached = await ResolveFallbackExchangeRateAsync(storeCurr, targetCurr, ct);
                fallbackFxCache[key] = cached;
            }

            return cached;
        }

        foreach (var request in requests)
        {
            if (request.ProductId == Guid.Empty || results.ContainsKey(request.ProductId))
            {
                continue;
            }

            var storeCurrency = string.IsNullOrWhiteSpace(request.StoreCurrencyCode)
                ? "USD"
                : request.StoreCurrencyCode.Trim().ToUpperInvariant();
            var targetCurrency = string.IsNullOrWhiteSpace(request.TargetCurrencyCode)
                ? storeCurrency
                : request.TargetCurrencyCode.Trim().ToUpperInvariant();
            var qty = Math.Max(1, request.Quantity);

            var unitPrice = TryResolveFromPriceLists(
                memberLists,
                marketLists,
                request.ProductId,
                targetCurrency,
                qty,
                market,
                request.StorePricesIncludeTax);
            if (unitPrice == null)
            {
                var (effectiveCurrency, exchangeRate) = await GetFallbackFxAsync(storeCurrency, targetCurrency);
                unitPrice = BuildDynamicOrFallbackResult(request, market, effectiveCurrency, exchangeRate);
            }

            IReadOnlyList<ResolvedPriceTier> tiers = memberLists.Count == 0 && marketLists.Count == 0
                ? []
                : await ResolvePriceTiersWithCandidatesAsync(
                    request,
                    storeCurrency,
                    targetCurrency,
                    market,
                    memberLists,
                    marketLists,
                    () => GetFallbackFxAsync(storeCurrency, targetCurrency));

            results[request.ProductId] = new ResolvedProductPriceWithTiers(unitPrice, tiers);
        }

        return results;
    }

    private async Task<IReadOnlyList<ResolvedPriceTier>> ResolvePriceTiersWithCandidatesAsync(
        PriceResolutionRequest request,
        string storeCurrency,
        string targetCurrency,
        Market? market,
        List<PriceListCandidate> memberLists,
        List<PriceListCandidate> marketLists,
        Func<Task<(string EffectiveCurrency, decimal ExchangeRate)>> getFallbackFxAsync)
    {
        var candidateQuantities = new SortedSet<int>();
        foreach (var list in memberLists.Concat(marketLists))
        {
            foreach (var entry in list.GetEntries(request.ProductId))
            {
                if (string.Equals(entry.CurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase) &&
                    entry.MinQuantity >= 1)
                {
                    candidateQuantities.Add(entry.MinQuantity);
                }
            }
        }

        if (!candidateQuantities.Any(q => q > 1))
        {
            return [];
        }

        candidateQuantities.Add(1);

        var resolvedBreaks = new List<(int MinQuantity, ResolvedProductPrice Resolved)>();

        foreach (var threshold in candidateQuantities)
        {
            var resolved = TryResolveFromPriceLists(
                memberLists,
                marketLists,
                request.ProductId,
                targetCurrency,
                threshold,
                market,
                request.StorePricesIncludeTax);

            if (resolved == null)
            {
                var (effectiveCurrency, exchangeRate) = await getFallbackFxAsync();
                resolved = BuildDynamicOrFallbackResult(
                    request,
                    market,
                    effectiveCurrency,
                    exchangeRate);
            }

            if (resolvedBreaks.Count > 0)
            {
                var prev = resolvedBreaks[^1].Resolved;
                if (prev.UnitPrice == resolved.UnitPrice &&
                    prev.PricesIncludeTax == resolved.PricesIncludeTax &&
                    string.Equals(prev.CurrencyCode, resolved.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            resolvedBreaks.Add((threshold, resolved));
        }

        if (resolvedBreaks.Count < 2)
        {
            return [];
        }

        // Never emit a tier table with mixed currencies (e.g. qty=1 falling back to store currency
        // when live FX is unavailable while qty=5+ resolves from a fixed foreign-currency PriceList).
        var firstCurrency = resolvedBreaks[0].Resolved.CurrencyCode;
        if (resolvedBreaks.Any(b => !string.Equals(b.Resolved.CurrencyCode, firstCurrency, StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }

        var tiers = new List<ResolvedPriceTier>(resolvedBreaks.Count);
        for (var i = 0; i < resolvedBreaks.Count; i++)
        {
            var (minQty, resolved) = resolvedBreaks[i];
            int? maxQty = i < resolvedBreaks.Count - 1
                ? resolvedBreaks[i + 1].MinQuantity - 1
                : null;

            tiers.Add(new ResolvedPriceTier
            {
                MinQuantity = minQty,
                MaxQuantity = maxQty,
                UnitPrice = resolved.UnitPrice,
                CompareAtPrice = resolved.CompareAtPrice,
                CurrencyCode = resolved.CurrencyCode,
                PricesIncludeTax = resolved.PricesIncludeTax,
                PriceListId = resolved.PriceListId,
                MarketId = resolved.MarketId,
                Source = resolved.Source
            });
        }

        return tiers;
    }

    private async Task<(Market? Market, List<PriceListCandidate> MemberLists, List<PriceListCandidate> MarketLists)> LoadPricingCandidatesAsync(
        PriceResolutionRequest request,
        CancellationToken ct)
    {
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

        var hasSegmentOrMemberContext =
            (request.CustomerSegmentIds != null && request.CustomerSegmentIds.Count > 0) ||
            (request.MemberGroupKeys != null && request.MemberGroupKeys.Count > 0) ||
            (request.MemberGroupNames != null && request.MemberGroupNames.Count > 0);

        List<PriceListCandidate> memberLists = hasSegmentOrMemberContext && activePriceLists.Count > 0
            ? activePriceLists.Where(pl => pl.Assignments.Any(a =>
                (a.AssignmentType == PriceListAssignmentType.CustomerSegment &&
                 a.CustomerSegmentId.HasValue &&
                 request.CustomerSegmentIds != null &&
                 request.CustomerSegmentIds.Contains(a.CustomerSegmentId.Value)) ||
                (a.AssignmentType == PriceListAssignmentType.MemberGroup &&
                 ((a.MemberGroupKey.HasValue && request.MemberGroupKeys != null && request.MemberGroupKeys.Contains(a.MemberGroupKey.Value)) ||
                  (!string.IsNullOrWhiteSpace(a.MemberGroupName) && request.MemberGroupNames != null &&
                   request.MemberGroupNames.Any(n => string.Equals(n, a.MemberGroupName, StringComparison.OrdinalIgnoreCase)))))))
                .Select(pl => new PriceListCandidate(pl)).ToList()
            : [];

        List<PriceListCandidate> marketLists = market != null && activePriceLists.Count > 0
            ? activePriceLists.Where(pl => pl.Assignments.Any(a =>
                a.AssignmentType == PriceListAssignmentType.Market &&
                a.MarketId == market.Id))
                .Select(pl => new PriceListCandidate(pl)).ToList()
            : [];

        return (market, memberLists, marketLists);
    }

    private ResolvedProductPrice? TryResolveFromPriceLists(
        List<PriceListCandidate> memberLists,
        List<PriceListCandidate> marketLists,
        Guid productId,
        string targetCurrency,
        int quantity,
        Market? market,
        bool storePricesIncludeTax)
    {
        if (memberLists.Count > 0)
        {
            var memberMatch = FindBestEntry(memberLists, productId, targetCurrency, quantity);
            if (memberMatch.Entry != null && memberMatch.PriceList != null)
            {
                return BuildFixedResult(
                    memberMatch.PriceList,
                    memberMatch.Entry,
                    market,
                    storePricesIncludeTax,
                    source: "MemberTierPriceList");
            }
        }

        if (marketLists.Count > 0)
        {
            var marketMatch = FindBestEntry(marketLists, productId, targetCurrency, quantity);
            if (marketMatch.Entry != null && marketMatch.PriceList != null)
            {
                return BuildFixedResult(
                    marketMatch.PriceList,
                    marketMatch.Entry,
                    market,
                    storePricesIncludeTax,
                    source: "MarketPriceList");
            }
        }

        return null;
    }

    private async Task<(string EffectiveCurrency, decimal ExchangeRate)> ResolveFallbackExchangeRateAsync(
        string storeCurrency,
        string targetCurrency,
        CancellationToken ct)
    {
        decimal exchangeRate = 1m;
        var effectiveCurrency = targetCurrency;
        if (!string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var fetchedRate = await exchangeRateCache.GetRateAsync(storeCurrency, targetCurrency, ct);
            if (fetchedRate.HasValue && fetchedRate.Value > 0m)
            {
                exchangeRate = fetchedRate.Value;
            }
            else
            {
                effectiveCurrency = storeCurrency;
            }
        }

        return (effectiveCurrency, exchangeRate);
    }

    private ResolvedProductPrice BuildDynamicOrFallbackResult(
        PriceResolutionRequest request,
        Market? market,
        string targetCurrency,
        decimal exchangeRate)
    {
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
                MinQuantity = 1,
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
            MinQuantity = 1,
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

        var rounded = roundingRule switch
        {
            MarketRoundingRule.NearestWhole => Math.Round(amount, 0, MidpointRounding.AwayFromZero),
            MarketRoundingRule.Dot99 => ApplyEndingCents(amount, 0.99m),
            MarketRoundingRule.Dot95 => ApplyEndingCents(amount, 0.95m),
            _ => currencyService.Round(amount, currencyCode)
        };

        // A price is never rounded down to free
        return rounded > 0m ? rounded : currencyService.Round(amount, currencyCode);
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
        IEnumerable<PriceListCandidate> candidates,
        Guid productId,
        string targetCurrency,
        int quantity)
    {
        foreach (var candidate in candidates)
        {
            var entry = candidate.GetEntries(productId)
                .Where(e =>
                    string.Equals(e.CurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase) &&
                    e.MinQuantity <= quantity)
                .OrderByDescending(e => e.MinQuantity)
                .FirstOrDefault();

            if (entry != null)
            {
                return (candidate.PriceList, entry);
            }
        }

        return (null, null);
    }

    /// <summary>
    /// Groups the entries by product once, so that a large batch does not read every entry again for each product.
    /// </summary>
    private static void IndexEntries(IEnumerable<PriceListCandidate> candidates, IReadOnlyList<PriceResolutionRequest> requests)
    {
        if (requests.Count < 2)
        {
            return;
        }

        var productIds = requests.Select(r => r.ProductId).ToHashSet();
        foreach (var candidate in candidates)
        {
            candidate.EntriesByProduct ??= candidate.PriceList.Entries
                .Where(e => productIds.Contains(e.ProductId))
                .ToLookup(e => e.ProductId);
        }
    }

    private sealed class PriceListCandidate(PriceList priceList)
    {
        public PriceList PriceList { get; } = priceList;

        public ILookup<Guid, PriceListEntry>? EntriesByProduct { get; set; }

        public IEnumerable<PriceListEntry> GetEntries(Guid productId) =>
            EntriesByProduct?[productId] ?? PriceList.Entries.Where(e => e.ProductId == productId);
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
            MinQuantity = Math.Max(1, entry.MinQuantity),
            PricesIncludeTax = entry.PricesIncludeTax ?? priceList.PricesIncludeTax ?? market?.PricesIncludeTax ?? storePricesIncludeTax,
            Source = source
        };
}
