using Merchello.Core.Data;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Warehouses.Helpers;

/// <summary>
/// Resolves store-scoped fallback warehouses and shipping options deterministically
/// across backoffice manual order creation, invoice editing, and draft order conversion.
/// </summary>
internal static class StoreWarehouseFallbackHelper
{
    public static async Task<Guid> ResolveFallbackWarehouseIdAsync(
        MerchelloDbContext db,
        Guid? storeId,
        Guid? preferredWarehouseId,
        bool requireShippingOptions,
        CancellationToken ct)
    {
        var warehouse = await ResolveFallbackWarehouseAsync(
            db,
            storeId,
            preferredWarehouseId,
            requireShippingOptions,
            ct);
        return warehouse?.Id ?? Guid.Empty;
    }

    public static async Task<Warehouse?> ResolveFallbackWarehouseAsync(
        MerchelloDbContext db,
        Guid? storeId,
        Guid? preferredWarehouseId,
        bool requireShippingOptions,
        CancellationToken ct)
    {
        var (restrictToAssigned, storeDefaultWarehouseId, assignedWarehouseIds) =
            await LoadStoreWarehousePolicyAsync(db, storeId, ct);

        var candidatePreferredId = preferredWarehouseId is { } pref && pref != Guid.Empty
            ? pref
            : storeDefaultWarehouseId;

        if (restrictToAssigned)
        {
            if (assignedWarehouseIds.Count == 0)
            {
                return null;
            }

            return await PickFromOrderedIdsAsync(
                db,
                assignedWarehouseIds,
                candidatePreferredId,
                requireShippingOptions,
                ct);
        }

        // Unrestricted store: prefer explicit store default/preferred warehouse, then store-assigned warehouses, then deterministic global order.
        if (candidatePreferredId.HasValue && candidatePreferredId.Value != Guid.Empty)
        {
            var preferred = await LoadWarehouseIfEligibleAsync(db, candidatePreferredId.Value, requireShippingOptions, ct);
            if (preferred != null)
            {
                return preferred;
            }
        }

        if (assignedWarehouseIds.Count > 0)
        {
            var assigned = await PickFromOrderedIdsAsync(
                db,
                assignedWarehouseIds,
                preferredId: null,
                requireShippingOptions,
                ct);
            if (assigned != null)
            {
                return assigned;
            }
        }

        var globalQuery = db.Warehouses
            .AsNoTracking()
            .Include(w => w.ShippingOptions)
            .AsQueryable();

        if (requireShippingOptions)
        {
            globalQuery = globalQuery.Where(w => w.ShippingOptions.Any());
        }

        return await globalQuery
            .OrderBy(w => w.Id)
            .FirstOrDefaultAsync(ct);
    }

    public static async Task<Guid> ResolveFallbackShippingOptionIdAsync(
        MerchelloDbContext db,
        Guid? storeId,
        Guid warehouseId,
        CancellationToken ct)
    {
        if (warehouseId != Guid.Empty)
        {
            var forWarehouse = await db.ShippingOptions
                .AsNoTracking()
                .Where(so => so.WarehouseId == warehouseId)
                .OrderBy(so => so.Id)
                .Select(so => so.Id)
                .FirstOrDefaultAsync(ct);
            if (forWarehouse != Guid.Empty)
            {
                return forWarehouse;
            }
        }

        var (restrictToAssigned, _, assignedWarehouseIds) = await LoadStoreWarehousePolicyAsync(db, storeId, ct);

        if (restrictToAssigned)
        {
            if (assignedWarehouseIds.Count == 0)
            {
                return Guid.Empty;
            }

            return await db.ShippingOptions
                .AsNoTracking()
                .Where(so => assignedWarehouseIds.Contains(so.WarehouseId))
                .OrderBy(so => so.Id)
                .Select(so => so.Id)
                .FirstOrDefaultAsync(ct);
        }

        if (assignedWarehouseIds.Count > 0)
        {
            var fromAssigned = await db.ShippingOptions
                .AsNoTracking()
                .Where(so => assignedWarehouseIds.Contains(so.WarehouseId))
                .OrderBy(so => so.Id)
                .Select(so => so.Id)
                .FirstOrDefaultAsync(ct);
            if (fromAssigned != Guid.Empty)
            {
                return fromAssigned;
            }
        }

        return await db.ShippingOptions
            .AsNoTracking()
            .OrderBy(so => so.Id)
            .Select(so => so.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static async Task<(bool RestrictToAssigned, Guid? StoreDefaultWarehouseId, List<Guid> AssignedWarehouseIds)>
        LoadStoreWarehousePolicyAsync(
            MerchelloDbContext db,
            Guid? storeId,
            CancellationToken ct)
    {
        if (!storeId.HasValue || storeId.Value == Guid.Empty)
        {
            return (false, null, []);
        }

        var store = await db.MerchelloStores
            .AsNoTracking()
            .Where(s => s.Id == storeId.Value)
            .Select(s => new { s.RestrictWarehousesToAssigned, s.DefaultWarehouseId })
            .FirstOrDefaultAsync(ct);

        var assignedIds = await db.MerchelloStoreWarehouses
            .AsNoTracking()
            .Where(sw => sw.StoreId == storeId.Value)
            .OrderBy(sw => sw.SortOrder)
            .ThenBy(sw => sw.WarehouseId)
            .Select(sw => sw.WarehouseId)
            .ToListAsync(ct);

        return (store?.RestrictWarehousesToAssigned ?? false, store?.DefaultWarehouseId, assignedIds);
    }

    private static async Task<Warehouse?> LoadWarehouseIfEligibleAsync(
        MerchelloDbContext db,
        Guid warehouseId,
        bool requireShippingOptions,
        CancellationToken ct)
    {
        var query = db.Warehouses
            .AsNoTracking()
            .Include(w => w.ShippingOptions)
            .Where(w => w.Id == warehouseId);

        if (requireShippingOptions)
        {
            query = query.Where(w => w.ShippingOptions.Any());
        }

        return await query.FirstOrDefaultAsync(ct);
    }

    private static async Task<Warehouse?> PickFromOrderedIdsAsync(
        MerchelloDbContext db,
        List<Guid> orderedWarehouseIds,
        Guid? preferredId,
        bool requireShippingOptions,
        CancellationToken ct)
    {
        var candidates = await db.Warehouses
            .AsNoTracking()
            .Include(w => w.ShippingOptions)
            .Where(w => orderedWarehouseIds.Contains(w.Id))
            .ToListAsync(ct);

        var eligibleById = candidates
            .Where(w => !requireShippingOptions || w.ShippingOptions.Any())
            .ToDictionary(w => w.Id);

        if (preferredId.HasValue && eligibleById.TryGetValue(preferredId.Value, out var preferred))
        {
            return preferred;
        }

        foreach (var id in orderedWarehouseIds)
        {
            if (eligibleById.TryGetValue(id, out var match))
            {
                return match;
            }
        }

        return null;
    }
}
