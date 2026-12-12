using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Merchello.Core.Data;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Warehouses.Services;

public class LocationsService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILocalityCatalog catalog,
    ICacheService cacheService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : ILocationsService
{
    public async Task<IReadOnlyCollection<CountryAvailability>> GetAvailableCountriesAsync(
        GetAvailableCountriesParameters parameters,
        CancellationToken ct = default)
    {
        var filter = storeContext?.GetScopeFilter();
        string cacheKey;
        string[] tags;
        if (filter is { IsAllStores: true, AllowedStoreIds: { } subset })
        {
            var orderedIds = subset.OrderBy(id => id).ToList();
            var subsetSegment = orderedIds.Count == 0
                ? "empty"
                : string.Join(",", orderedIds.Select(id => id.ToString("N")));
            cacheKey = $"merchello:AvailableCountries:subset:{subsetSegment}";
            tags = ["locations", .. orderedIds.Select(StoreCacheKeyHelper.BuildStoreTag)];
        }
        else if (filter is { IsAllStores: false } && filter.Value.StoreId != Guid.Empty)
        {
            var storeId = filter.Value.StoreId;
            cacheKey = StoreCacheKeyHelper.BuildKey(storeId, "locations", "AvailableCountries");
            tags = ["locations", StoreCacheKeyHelper.BuildStoreTag(storeId)];
        }
        else
        {
            cacheKey = "merchello:AvailableCountries";
            tags = ["locations"];
        }

        return await cacheService.GetOrCreateAsync(
            cacheKey,
            async cancellationToken => await LoadAvailableCountriesAsync(cancellationToken),
            TimeSpan.FromMinutes(5),
            tags,
            ct);
    }

    private async Task<IReadOnlyCollection<CountryAvailability>> LoadAvailableCountriesAsync(CancellationToken ct)
    {
        var allowedWarehouseIds = await ResolveAllowedWarehouseIdsAsync(ct);

        List<Warehouse> warehouses;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            warehouses = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Warehouses.AsNoTracking().AsQueryable();
                if (allowedWarehouseIds != null)
                {
                    query = query.Where(w => allowedWarehouseIds.Contains(w.Id));
                }

                return await query.ToListAsync(ct);
            });
            scope.Complete();
        }

        if (warehouses.Count == 0)
        {
            return [];
        }

        var allCountries = await catalog.GetCountriesAsync(ct);
        var countryMap = allCountries.ToDictionary(x => x.Code, x => x.Name, StringComparer.OrdinalIgnoreCase);

        // Candidate country codes = full catalog + any custom explicit country codes on warehouses
        var candidateCodes = new HashSet<string>(countryMap.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var w in warehouses)
        {
            foreach (var r in w.ServiceRegions)
            {
                if (!r.IsExcluded && !string.IsNullOrWhiteSpace(r.CountryCode) && r.CountryCode.Trim() != "*")
                {
                    candidateCodes.Add(r.CountryCode.Trim().ToUpperInvariant());
                }
            }
        }

        // Union across warehouses: a country is available if ANY warehouse can serve it
        var available = candidateCodes
            .Where(code => warehouses.Any(w => CanWarehouseServeCountry(w, code)))
            .OrderBy(c => countryMap.TryGetValue(c, out var nm) ? nm : c, StringComparer.OrdinalIgnoreCase)
            .Select(code => new CountryAvailability(
                code.ToUpperInvariant(),
                countryMap.TryGetValue(code, out var name) ? name : code.ToUpperInvariant()))
            .ToList();

        return available;
    }

    public async Task<IReadOnlyCollection<RegionAvailability>> GetAvailableRegionsAsync(
        GetAvailableRegionsParameters parameters,
        CancellationToken ct = default)
    {
        var countryCode = parameters.CountryCode;
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return Array.Empty<RegionAvailability>();
        }

        var code = countryCode.Trim().ToUpperInvariant();

        var regionsCatalog = await catalog.GetRegionsAsync(code, ct);
        if (regionsCatalog.Count == 0)
        {
            // No known regions for this country -> signal UI to allow free text
            return Array.Empty<RegionAvailability>();
        }

        var allowedWarehouseIds = await ResolveAllowedWarehouseIdsAsync(ct);

        List<Warehouse> warehouses;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            warehouses = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Warehouses.AsNoTracking().AsQueryable();
                if (allowedWarehouseIds != null)
                {
                    query = query.Where(w => allowedWarehouseIds.Contains(w.Id));
                }

                return await query.ToListAsync(ct);
            });
            scope.Complete();
        }

        if (warehouses.Count == 0)
        {
            return Array.Empty<RegionAvailability>();
        }

        // Union across warehouses: a region is available if ANY warehouse can serve (country, region)
        var result = regionsCatalog
            .Where(r => warehouses.Any(w => w.CanServeRegion(code, r.RegionCode)))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => new RegionAvailability(code, r.RegionCode.ToUpperInvariant(), r.Name))
            .ToList();

        return result;
    }

    private Task<HashSet<Guid>?> ResolveAllowedWarehouseIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

    public async Task<IReadOnlyCollection<CountryAvailability>> GetAvailableCountriesForWarehouseAsync(
        GetAvailableCountriesForWarehouseParameters parameters,
        CancellationToken ct = default)
    {
        var warehouseId = parameters.WarehouseId;
        Warehouse? warehouse;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            warehouse = await scope.ExecuteWithContextAsync(async db =>
                await db.Warehouses
                    .AsNoTracking()
                    .FirstOrDefaultAsync(w => w.Id == warehouseId, ct));
            scope.Complete();
        }

        if (warehouse == null)
        {
            return [];
        }

        var allCountries = await catalog.GetCountriesAsync(ct);
        var countryMap = allCountries.ToDictionary(x => x.Code, x => x.Name, StringComparer.OrdinalIgnoreCase);

        var candidateCodes = new HashSet<string>(countryMap.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var r in warehouse.ServiceRegions)
        {
            if (!r.IsExcluded && !string.IsNullOrWhiteSpace(r.CountryCode) && r.CountryCode.Trim() != "*")
            {
                candidateCodes.Add(r.CountryCode.Trim().ToUpperInvariant());
            }
        }

        var result = candidateCodes
            .Where(code => CanWarehouseServeCountry(warehouse, code))
            .OrderBy(c => countryMap.TryGetValue(c, out var nm) ? nm : c, StringComparer.OrdinalIgnoreCase)
            .Select(code => new CountryAvailability(
                code.ToUpperInvariant(),
                countryMap.TryGetValue(code, out var name) ? name : code.ToUpperInvariant()))
            .ToList();

        return result;
    }

    public async Task<IReadOnlyCollection<RegionAvailability>> GetAvailableRegionsForWarehouseAsync(
        GetAvailableRegionsForWarehouseParameters parameters,
        CancellationToken ct = default)
    {
        var warehouseId = parameters.WarehouseId;
        var countryCode = parameters.CountryCode;
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return [];
        }

        var code = countryCode.Trim().ToUpperInvariant();

        var regionsCatalog = await catalog.GetRegionsAsync(code, ct);
        if (regionsCatalog.Count == 0)
        {
            // No known regions for this country -> signal UI to allow free text
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var warehouse = await scope.ExecuteWithContextAsync(async db =>
            await db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == warehouseId, ct));
        scope.Complete();

        if (warehouse == null)
        {
            return [];
        }

        var result = regionsCatalog
            .Where(r => warehouse.CanServeRegion(code, r.RegionCode))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => new RegionAvailability(code, r.RegionCode.ToUpperInvariant(), r.Name))
            .ToList();

        return result;
    }

    private static bool CanWarehouseServeCountry(Warehouse warehouse, string countryCode)
    {
        if (warehouse.CanServeRegion(countryCode))
        {
            return true;
        }

        // Also treat a country as available if the warehouse serves at least one specific state/region in that country
        return warehouse.ServiceRegions.Any(r =>
            string.Equals(r.CountryCode?.Trim(), countryCode, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(r.RegionCode) &&
            !r.IsExcluded &&
            warehouse.CanServeRegion(countryCode, r.RegionCode));
    }
}

