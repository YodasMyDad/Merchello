using System.Linq.Expressions;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Which stock records checkout sells from: a physical variant needs a record in one of the warehouses of its product
/// (see <c>WarehouseService.SelectWarehouseForProduct</c>). Without a record it is out of stock. Digital products need
/// none, and an exploded bundle sells from the records of its components, so callers handle those two first.
/// </summary>
internal static class SellableStockRule
{
    /// <summary>
    /// For a query: <c>p.ProductWarehouses.AsQueryable().Any(canSell)</c>.
    /// </summary>
    /// <param name="allowedWarehouseIds">The warehouses of the active store, or null for all.</param>
    /// <param name="countsBackorders">Whether a record without stock that still takes backorders counts.</param>
    public static Expression<Func<ProductWarehouse, bool>> CanSell(IReadOnlyCollection<Guid>? allowedWarehouseIds, bool countsBackorders)
    {
        var isRestricted = allowedWarehouseIds != null;
        var allowed = allowedWarehouseIds?.ToList() ?? [];
        return pw =>
            (!isRestricted || allowed.Contains(pw.WarehouseId)) &&
            (!pw.Product.ProductRoot.ProductRootWarehouses.Any() ||
             pw.Product.ProductRoot.ProductRootWarehouses.Any(rw => rw.WarehouseId == pw.WarehouseId)) &&
            (!pw.TrackStock ||
             pw.Stock > pw.ReservedStock ||
             (countsBackorders &&
              pw.AllowBackorder &&
              (!pw.BackorderLimit.HasValue || (pw.Stock + pw.BackorderLimit.Value) > pw.ReservedStock)));
    }

    /// <summary>
    /// Whether checkout looks at this warehouse for the product. A product without linked warehouses uses every record.
    /// </summary>
    public static bool IsWarehouseOfProduct(Guid warehouseId, IReadOnlySet<Guid> productWarehouseIds) =>
        productWarehouseIds.Count == 0 || productWarehouseIds.Contains(warehouseId);
}
