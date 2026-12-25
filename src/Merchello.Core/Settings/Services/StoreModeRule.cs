using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Settings.Services;

/// <summary>Simple Mode shows one warehouse, so a store with several cannot switch to it.</summary>
internal static class StoreModeRule
{
    /// <summary>The warehouses that the store can use, the oldest first.</summary>
    public static Task<List<Guid>> GetWarehouseIdsAsync(MerchelloDbContext db, MerchelloStore store, CancellationToken ct) => db.Warehouses
        .AsNoTracking()
        .Where(w => !store.RestrictWarehousesToAssigned ||
                    db.MerchelloStoreWarehouses.Any(sw => sw.StoreId == store.Id && sw.WarehouseId == w.Id))
        .OrderBy(w => w.DateCreated)
        .Select(w => w.Id)
        .ToListAsync(ct);

    /// <summary>Returns why the store cannot use Simple Mode, or <c>null</c> when it can.</summary>
    public static string? GetSimpleModeError(int warehouseCount) => warehouseCount > 1
        ? $"Cannot switch to Simple Mode while {warehouseCount} warehouses exist. Consolidate to a single warehouse first."
        : null;

    /// <summary>
    /// Makes the only warehouse of a store that switches to Simple Mode its default, and links the physical products that
    /// have no warehouse to it. Simple Mode has no page to do that by hand.
    /// </summary>
    /// <returns>The number of products that were linked.</returns>
    public static async Task<int> UseSingleWarehouseAsync(
        MerchelloDbContext db,
        MerchelloStore store,
        IReadOnlyList<Guid> warehouseIds,
        CancellationToken ct)
    {
        if (warehouseIds.Count != 1)
        {
            if (warehouseIds.Count == 0)
            {
                store.DefaultWarehouseId = null;
            }

            return 0;
        }

        var warehouseId = warehouseIds[0];
        store.DefaultWarehouseId = warehouseId;
        var unlinkedRoots = await db.RootProducts
            .AsNoTracking()
            .AsSplitQuery()
            .Where(pr => !pr.IsDigitalProduct && !pr.ProductRootWarehouses.Any())
            .Where(pr => !store.RestrictCatalogToAssignedProducts ||
                         db.MerchelloStoreProducts.Any(sp => sp.StoreId == store.Id && sp.ProductRootId == pr.Id))
            .Include(pr => pr.Products)
                .ThenInclude(p => p.ProductWarehouses)
            .ToListAsync(ct);

        foreach (var root in unlinkedRoots)
        {
            db.ProductRootWarehouses.Add(new ProductRootWarehouse
            {
                ProductRootId = root.Id,
                WarehouseId = warehouseId,
                PriorityOrder = 1
            });

            foreach (var variant in root.Products.Where(v => v.ProductWarehouses.All(pw => pw.WarehouseId != warehouseId)))
            {
                db.ProductWarehouses.Add(new ProductWarehouse
                {
                    ProductId = variant.Id,
                    WarehouseId = warehouseId,
                    // A variant tracked elsewhere starts empty here, so a sold-out one stays sold out
                    TrackStock = variant.ProductWarehouses.Any(pw => pw.TrackStock)
                });
            }
        }

        return unlinkedRoots.Count;
    }
}
