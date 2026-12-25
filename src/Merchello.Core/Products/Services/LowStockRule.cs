using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Which stock records can make the shop run low: those that checkout sells from (see <see cref="SellableStockRule"/>).
/// That is the stock of a product at its own warehouses, and of the parts of a bundle at the warehouses of the bundle
/// (see <see cref="BundlePhysicalParts"/>). All other records can stay low forever, and ordering more does not help.
/// </summary>
internal static class LowStockRule
{
    /// <summary>
    /// The records among <paramref name="records"/> that can make the shop run low. The number of queries does not depend
    /// on the number of records.
    /// </summary>
    public static async Task<HashSet<(Guid ProductId, Guid WarehouseId)>> LoadWatchedAsync(
        MerchelloDbContext db,
        IQueryable<ProductWarehouse> records,
        CancellationToken cancellationToken)
    {
        var candidates = await records
            .AsNoTracking()
            .Where(pw => !pw.Product.ProductRoot.IsDigitalProduct)
            .Select(pw => new
            {
                pw.ProductId,
                pw.WarehouseId,
                IsLinked = pw.Product.ProductRoot.ProductRootWarehouses.Any(rw => rw.WarehouseId == pw.WarehouseId),
                IsExplodedBundle = pw.Product.IsBundle &&
                    pw.Product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents
            })
            .ToListAsync(cancellationToken);
        if (candidates.All(c => c.IsLinked && !c.IsExplodedBundle))
        {
            return candidates.Select(c => (c.ProductId, c.WarehouseId)).ToHashSet();
        }

        var partsByBundle = await BundlePhysicalParts.LoadAllAsync(db, cancellationToken);
        var bundleWarehouses = await db.Products
            .AsNoTracking()
            .Where(p =>
                p.IsBundle &&
                p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
                !p.ProductRoot.IsDigitalProduct)
            .SelectMany(p => p.ProductRoot.ProductRootWarehouses, (p, rw) => new { p.Id, rw.WarehouseId })
            .ToListAsync(cancellationToken);
        var soldInBundles = bundleWarehouses
            .SelectMany(b => partsByBundle.GetValueOrDefault(b.Id, []).Keys, (b, partId) => (partId, b.WarehouseId))
            .ToHashSet();

        return candidates
            .Where(c =>
                soldInBundles.Contains((c.ProductId, c.WarehouseId)) ||
                (c.IsLinked && !(c.IsExplodedBundle && partsByBundle.ContainsKey(c.ProductId))))
            .Select(c => (c.ProductId, c.WarehouseId))
            .ToHashSet();
    }

    public static async Task<bool> IsWatchedAsync(
        MerchelloDbContext db,
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken) =>
        (await LoadWatchedAsync(
            db,
            db.ProductWarehouses.Where(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId),
            cancellationToken)).Count > 0;
}
