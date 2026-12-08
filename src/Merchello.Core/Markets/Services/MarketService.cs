using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Factories;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Markets.Services;

public class MarketService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    MarketFactory marketFactory,
    ICacheService cacheService,
    IStoreContext? storeContext = null) : IMarketService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    public async Task<List<Market>> GetMarketsAsync(bool includeInactive = true, CancellationToken ct = default)
    {
        var filter = storeContext?.GetScopeFilter();
        List<Market> all;

        async Task<List<Market>> LoadAsync(CancellationToken token)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var list = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Markets
                    .AsNoTracking()
                    .Include(m => m.Countries)
                    .ApplyStoreScope(storeContext, m => m.StoreId);

                return await query
                    .OrderByDescending(m => m.IsDefault)
                    .ThenBy(m => m.SortOrder)
                    .ThenBy(m => m.Name)
                    .ToListAsync(token);
            });
            scope.Complete();
            return list;
        }

        if (filter is { IsAllStores: true, IsUnrestrictedAllStores: false })
        {
            all = await LoadAsync(ct);
        }
        else
        {
            var cacheKey = BuildMarketsCacheKey(filter);
            all = await cacheService.GetOrCreateAsync(
                cacheKey,
                LoadAsync,
                CacheTtl,
                tags: BuildCacheTags(filter),
                cancellationToken: ct);
        }

        return includeInactive ? all : all.Where(m => m.IsActive).ToList();
    }

    public async Task<Market?> GetMarketByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var market = await scope.ExecuteWithContextAsync(async db =>
            await db.Markets
                .AsNoTracking()
                .Include(m => m.Countries)
                .ApplyStoreScope(storeContext, m => m.StoreId)
                .FirstOrDefaultAsync(m => m.Id == id, ct));
        scope.Complete();
        return market;
    }

    public async Task<Market?> ResolveMarketForCountryAsync(string? countryCode, CancellationToken ct = default)
    {
        var activeMarkets = await GetMarketsAsync(includeInactive: false, ct);
        if (activeMarkets.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            var normalized = countryCode.Trim().ToUpperInvariant();
            // Prefer explicit priority (SortOrder -> Name) over IsDefault so a higher-priority regional market
            // wins over a catch-all default market that also includes the country.
            var matched = activeMarkets
                .Where(m => m.Countries.Any(c => string.Equals(c.CountryCode, normalized, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(m => m.SortOrder)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (matched != null)
            {
                return matched;
            }
        }

        return activeMarkets.FirstOrDefault(m => m.IsDefault);
    }

    public async Task<CrudResult<Market>> CreateMarketAsync(CreateMarketDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<Market>();
        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            result.AddErrorMessage("Market name is required.");
            return result;
        }

        var storeId = storeContext?.GetStampStoreId();
        var market = marketFactory.CreateMarket(
            name: dto.Name,
            alias: dto.Alias,
            currencyCode: dto.CurrencyCode,
            storeId: storeId,
            defaultCulture: dto.DefaultCulture,
            pricesIncludeTax: dto.PricesIncludeTax,
            shippingPricesIncludeTax: dto.ShippingPricesIncludeTax,
            percentageAdjustment: dto.PercentageAdjustment,
            roundingRule: dto.RoundingRule,
            isDefault: dto.IsDefault,
            isActive: dto.IsActive,
            sortOrder: dto.SortOrder);

        if (string.IsNullOrWhiteSpace(market.Alias))
        {
            result.AddErrorMessage("Market alias is required.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var saved = await scope.ExecuteWithContextAsync(async db =>
            {
                var duplicate = await db.Markets.AnyAsync(
                    m => m.StoreId == storeId && m.Alias == market.Alias,
                    ct);
                if (duplicate)
                {
                    result.AddErrorMessage($"A market with alias '{market.Alias}' already exists.");
                    return false;
                }

                if (market.IsDefault)
                {
                    var previousDefaults = await db.Markets
                        .Where(m => m.StoreId == storeId && m.IsDefault)
                        .ToListAsync(ct);
                    foreach (var prev in previousDefaults)
                    {
                        prev.IsDefault = false;
                        prev.DateUpdatedUtc = DateTime.UtcNow;
                    }
                }

                db.Markets.Add(market);

                foreach (var code in NormalizeCountryCodes(dto.CountryCodes))
                {
                    db.MarketCountries.Add(marketFactory.CreateMarketCountry(market.Id, code));
                }

                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!saved)
            {
                return result;
            }

            scope.Complete();
        }

        await InvalidateCachesAsync(storeId, ct);
        result.ResultObject = await GetMarketByIdAsync(market.Id, ct) ?? market;
        return result;
    }

    public async Task<CrudResult<Market>> UpdateMarketAsync(Guid id, UpdateMarketDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<Market>();
        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            result.AddErrorMessage("Market name is required.");
            return result;
        }

        Guid? affectedStoreId = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var updated = await scope.ExecuteWithContextAsync(async db =>
            {
                var market = await db.Markets
                    .Include(m => m.Countries)
                    .FirstOrDefaultAsync(m => m.Id == id, ct);
                if (market == null)
                {
                    result.AddErrorMessage("Market not found.");
                    return false;
                }

                affectedStoreId = market.StoreId;
                market.Name = dto.Name.Trim();
                market.CurrencyCode = string.IsNullOrWhiteSpace(dto.CurrencyCode)
                    ? market.CurrencyCode
                    : dto.CurrencyCode.Trim().ToUpperInvariant();
                market.DefaultCulture = string.IsNullOrWhiteSpace(dto.DefaultCulture) ? null : dto.DefaultCulture.Trim();
                market.PricesIncludeTax = dto.PricesIncludeTax;
                market.ShippingPricesIncludeTax = dto.ShippingPricesIncludeTax;
                market.PercentageAdjustment = dto.PercentageAdjustment;
                market.RoundingRule = dto.RoundingRule;
                market.IsActive = dto.IsActive;
                market.SortOrder = dto.SortOrder;
                market.DateUpdatedUtc = DateTime.UtcNow;

                if (dto.IsDefault && !market.IsDefault)
                {
                    var previousDefaults = await db.Markets
                        .Where(m => m.StoreId == market.StoreId && m.IsDefault && m.Id != market.Id)
                        .ToListAsync(ct);
                    foreach (var prev in previousDefaults)
                    {
                        prev.IsDefault = false;
                        prev.DateUpdatedUtc = DateTime.UtcNow;
                    }
                }

                market.IsDefault = dto.IsDefault;

                if (market.Countries.Count > 0)
                {
                    db.MarketCountries.RemoveRange(market.Countries);
                }

                foreach (var code in NormalizeCountryCodes(dto.CountryCodes))
                {
                    db.MarketCountries.Add(marketFactory.CreateMarketCountry(market.Id, code));
                }

                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!updated)
            {
                return result;
            }

            scope.Complete();
        }

        await InvalidateCachesAsync(affectedStoreId, ct);
        result.ResultObject = await GetMarketByIdAsync(id, ct);
        return result;
    }

    public async Task<CrudResult<bool>> DeleteMarketAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        Guid? affectedStoreId = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var deleted = await scope.ExecuteWithContextAsync(async db =>
            {
                var market = await db.Markets
                    .ApplyStoreScope(storeContext, m => m.StoreId)
                    .FirstOrDefaultAsync(m => m.Id == id, ct);
                if (market == null)
                {
                    result.AddErrorMessage("Market not found.");
                    return false;
                }

                affectedStoreId = market.StoreId;
                db.Markets.Remove(market);
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!deleted)
            {
                return result;
            }

            scope.Complete();
        }

        await InvalidateCachesAsync(affectedStoreId, ct);
        result.ResultObject = true;
        return result;
    }

    private static List<string> NormalizeCountryCodes(IEnumerable<string>? codes) =>
        (codes ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Where(c => c.Length == 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string BuildMarketsCacheKey(StoreScopeFilter? filter)
    {
        if (filter is { IsUnrestrictedAllStores: true })
        {
            return $"{Constants.CacheKeys.MarketsPrefix}all-stores";
        }

        var storeId = filter?.StoreId;
        return storeId.HasValue && storeId.Value != Guid.Empty
            ? StoreCacheKeyHelper.BuildKey(storeId.Value, "markets", "all")
            : $"{Constants.CacheKeys.MarketsPrefix}all";
    }

    private static IEnumerable<string> BuildCacheTags(StoreScopeFilter? filter)
    {
        if (filter is { IsAllStores: true })
        {
            return [Constants.CacheTags.Markets];
        }

        var storeId = filter?.StoreId;
        return storeId.HasValue && storeId.Value != Guid.Empty
            ? [Constants.CacheTags.Markets, StoreCacheKeyHelper.BuildStoreTag(storeId.Value)]
            : [Constants.CacheTags.Markets];
    }

    private async Task InvalidateCachesAsync(Guid? storeId, CancellationToken ct)
    {
        await cacheService.RemoveByTagAsync(Constants.CacheTags.Markets, ct);
        if (storeId.HasValue && storeId.Value != Guid.Empty)
        {
            await cacheService.RemoveByTagAsync(StoreCacheKeyHelper.BuildStoreTag(storeId.Value), ct);
        }
    }
}
