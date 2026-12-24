using Merchello.Core.Data;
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
}
