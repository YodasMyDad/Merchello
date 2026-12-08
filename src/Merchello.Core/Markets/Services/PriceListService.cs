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

public class PriceListService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    MarketFactory marketFactory,
    ICacheService cacheService,
    IStoreContext? storeContext = null) : IPriceListService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    public async Task<List<PriceList>> GetPriceListsAsync(bool includeInactive = true, CancellationToken ct = default)
    {
        var filter = storeContext?.GetScopeFilter();
        List<PriceList> all;

        async Task<List<PriceList>> LoadAsync(CancellationToken token)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var list = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.PriceLists
                    .AsNoTracking()
                    .Include(pl => pl.Assignments)
                    .Include(pl => pl.Entries)
                    .AsSplitQuery()
                    .ApplyStoreScope(storeContext, pl => pl.StoreId);

                return await query
                    .OrderBy(pl => pl.Priority)
                    .ThenBy(pl => pl.Name)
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
            var cacheKey = BuildCacheKey(filter);
            all = await cacheService.GetOrCreateAsync(
                cacheKey,
                LoadAsync,
                CacheTtl,
                tags: BuildCacheTags(filter),
                cancellationToken: ct);
        }

        return includeInactive ? all : all.Where(pl => pl.IsActive).ToList();
    }

    public async Task<PriceList?> GetPriceListByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var item = await scope.ExecuteWithContextAsync(async db =>
            await db.PriceLists
                .AsNoTracking()
                .Include(pl => pl.Assignments)
                .Include(pl => pl.Entries)
                .AsSplitQuery()
                .ApplyStoreScope(storeContext, pl => pl.StoreId)
                .FirstOrDefaultAsync(pl => pl.Id == id, ct));
        scope.Complete();
        return item;
    }

    public async Task<CrudResult<PriceList>> CreatePriceListAsync(CreatePriceListDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<PriceList>();
        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            result.AddErrorMessage("Price list name is required.");
            return result;
        }

        var storeId = storeContext?.GetStampStoreId();
        var priceList = marketFactory.CreatePriceList(
            name: dto.Name,
            alias: dto.Alias,
            currencyCode: dto.CurrencyCode,
            storeId: storeId,
            pricesIncludeTax: dto.PricesIncludeTax,
            priority: dto.Priority,
            isActive: dto.IsActive,
            startsAtUtc: dto.StartsAtUtc,
            endsAtUtc: dto.EndsAtUtc);

        if (string.IsNullOrWhiteSpace(priceList.Alias))
        {
            result.AddErrorMessage("Price list alias is required.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var saved = await scope.ExecuteWithContextAsync(async db =>
            {
                var duplicate = await db.PriceLists.AnyAsync(
                    pl => pl.StoreId == storeId && pl.Alias == priceList.Alias,
                    ct);
                if (duplicate)
                {
                    result.AddErrorMessage($"A price list with alias '{priceList.Alias}' already exists.");
                    return false;
                }

                db.PriceLists.Add(priceList);

                foreach (var a in dto.Assignments ?? [])
                {
                    db.PriceListAssignments.Add(marketFactory.CreateAssignment(
                        priceList.Id,
                        a.AssignmentType,
                        a.MarketId,
                        a.CustomerSegmentId,
                        a.MemberGroupKey,
                        a.MemberGroupName));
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
        result.ResultObject = await GetPriceListByIdAsync(priceList.Id, ct) ?? priceList;
        return result;
    }

    public async Task<CrudResult<PriceList>> UpdatePriceListAsync(Guid id, UpdatePriceListDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<PriceList>();
        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            result.AddErrorMessage("Price list name is required.");
            return result;
        }

        Guid? affectedStoreId = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var updated = await scope.ExecuteWithContextAsync(async db =>
            {
                var priceList = await db.PriceLists
                    .Include(pl => pl.Assignments)
                    .ApplyStoreScope(storeContext, pl => pl.StoreId)
                    .FirstOrDefaultAsync(pl => pl.Id == id, ct);
                if (priceList == null)
                {
                    result.AddErrorMessage("Price list not found.");
                    return false;
                }

                affectedStoreId = priceList.StoreId;
                priceList.Name = dto.Name.Trim();
                priceList.CurrencyCode = string.IsNullOrWhiteSpace(dto.CurrencyCode)
                    ? priceList.CurrencyCode
                    : dto.CurrencyCode.Trim().ToUpperInvariant();
                priceList.PricesIncludeTax = dto.PricesIncludeTax;
                priceList.Priority = dto.Priority;
                priceList.IsActive = dto.IsActive;
                priceList.StartsAtUtc = dto.StartsAtUtc;
                priceList.EndsAtUtc = dto.EndsAtUtc;
                priceList.DateUpdatedUtc = DateTime.UtcNow;

                if (priceList.Assignments.Count > 0)
                {
                    db.PriceListAssignments.RemoveRange(priceList.Assignments);
                }

                foreach (var a in dto.Assignments ?? [])
                {
                    db.PriceListAssignments.Add(marketFactory.CreateAssignment(
                        priceList.Id,
                        a.AssignmentType,
                        a.MarketId,
                        a.CustomerSegmentId,
                        a.MemberGroupKey,
                        a.MemberGroupName));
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
        result.ResultObject = await GetPriceListByIdAsync(id, ct);
        return result;
    }

    public async Task<CrudResult<bool>> DeletePriceListAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        Guid? affectedStoreId = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var deleted = await scope.ExecuteWithContextAsync(async db =>
            {
                var priceList = await db.PriceLists
                    .ApplyStoreScope(storeContext, pl => pl.StoreId)
                    .FirstOrDefaultAsync(pl => pl.Id == id, ct);
                if (priceList == null)
                {
                    result.AddErrorMessage("Price list not found.");
                    return false;
                }

                affectedStoreId = priceList.StoreId;
                db.PriceLists.Remove(priceList);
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

    public async Task<CrudResult<List<PriceListEntry>>> UpsertEntriesAsync(
        Guid priceListId,
        List<UpsertPriceListEntryDto> entries,
        CancellationToken ct = default)
    {
        var result = new CrudResult<List<PriceListEntry>>();
        Guid? affectedStoreId = null;
        List<PriceListEntry> savedEntries = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWithContextAsync(async db =>
            {
                var priceList = await db.PriceLists
                    .Include(pl => pl.Entries)
                    .ApplyStoreScope(storeContext, pl => pl.StoreId)
                    .FirstOrDefaultAsync(pl => pl.Id == priceListId, ct);
                if (priceList == null)
                {
                    result.AddErrorMessage("Price list not found.");
                    return false;
                }

                affectedStoreId = priceList.StoreId;

                foreach (var dto in entries ?? [])
                {
                    if (dto.ProductId == Guid.Empty || dto.Price < 0m)
                    {
                        continue;
                    }

                    var currency = string.IsNullOrWhiteSpace(dto.CurrencyCode)
                        ? priceList.CurrencyCode
                        : dto.CurrencyCode.Trim().ToUpperInvariant();
                    var minQty = Math.Max(1, dto.MinQuantity);

                    var existing = priceList.Entries.FirstOrDefault(e =>
                        e.ProductId == dto.ProductId &&
                        string.Equals(e.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase) &&
                        e.MinQuantity == minQty);

                    if (existing != null)
                    {
                        existing.Price = dto.Price;
                        existing.CompareAtPrice = dto.CompareAtPrice;
                        existing.PricesIncludeTax = dto.PricesIncludeTax;
                        savedEntries.Add(existing);
                    }
                    else
                    {
                        var created = marketFactory.CreatePriceListEntry(
                            priceListId,
                            dto.ProductId,
                            currency,
                            dto.Price,
                            dto.CompareAtPrice,
                            minQty,
                            dto.PricesIncludeTax);
                        db.PriceListEntries.Add(created);
                        // Also add to navigation collection so duplicate keys in the same batch update rather than insert twice
                        priceList.Entries.Add(created);
                        savedEntries.Add(created);
                    }
                }

                priceList.DateUpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await InvalidateCachesAsync(affectedStoreId, ct);
        result.ResultObject = savedEntries;
        return result;
    }

    public async Task<CrudResult<bool>> DeleteEntryAsync(Guid priceListId, Guid entryId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        Guid? affectedStoreId = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWithContextAsync(async db =>
            {
                var entry = await db.PriceListEntries
                    .Include(e => e.PriceList)
                    .ApplyStoreScope(storeContext, e => e.PriceList!.StoreId)
                    .FirstOrDefaultAsync(e => e.Id == entryId && e.PriceListId == priceListId, ct);
                if (entry == null)
                {
                    result.AddErrorMessage("Price list entry not found.");
                    return false;
                }

                affectedStoreId = entry.PriceList?.StoreId;
                db.PriceListEntries.Remove(entry);
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await InvalidateCachesAsync(affectedStoreId, ct);
        result.ResultObject = true;
        return result;
    }

    private static string BuildCacheKey(StoreScopeFilter? filter)
    {
        if (filter is { IsUnrestrictedAllStores: true })
        {
            return $"{Constants.CacheKeys.PriceListsPrefix}all-stores";
        }

        var storeId = filter?.StoreId;
        return storeId.HasValue && storeId.Value != Guid.Empty
            ? StoreCacheKeyHelper.BuildKey(storeId.Value, "price-lists", "all")
            : $"{Constants.CacheKeys.PriceListsPrefix}all";
    }

    private static IEnumerable<string> BuildCacheTags(StoreScopeFilter? filter)
    {
        if (filter is { IsAllStores: true })
        {
            return [Constants.CacheTags.PriceLists];
        }

        var storeId = filter?.StoreId;
        return storeId.HasValue && storeId.Value != Guid.Empty
            ? [Constants.CacheTags.PriceLists, StoreCacheKeyHelper.BuildStoreTag(storeId.Value)]
            : [Constants.CacheTags.PriceLists];
    }

    private async Task InvalidateCachesAsync(Guid? storeId, CancellationToken ct)
    {
        await cacheService.RemoveByTagAsync(Constants.CacheTags.PriceLists, ct);
        if (storeId.HasValue && storeId.Value != Guid.Empty)
        {
            await cacheService.RemoveByTagAsync(StoreCacheKeyHelper.BuildStoreTag(storeId.Value), ct);
        }
    }
}
