using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// The stock that a draft order holds until its buyer orders. The order reserves the stock itself, so the draft order
/// lets go of it.
/// </summary>
internal static class DraftOrderHold
{
    /// <summary>
    /// Ends the hold of a draft order that this write has just claimed for the order. Checkout ends it before it reserves
    /// the stock, but staff on another server can save the quote with a new hold after that.
    /// </summary>
    /// <returns>The stock that was held, to give back once the write is saved.</returns>
    public static async Task<List<StockHold>> EndAsync(MerchelloDbContext db, DraftOrder claimed, CancellationToken ct)
    {
        if (!claimed.ReserveInventory)
        {
            return [];
        }

        await db.DraftOrders
            .Where(draft => draft.Id == claimed.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(draft => draft.ReserveInventory, false)
                .SetProperty(draft => draft.ReserveInventoryUntilUtc, (DateTime?)null), ct);

        // A download was never held
        var productIds = claimed.LineItems.Where(line => line.ProductId.HasValue).Select(line => line.ProductId!.Value).Distinct().ToList();
        var digitalIds = await db.Products
            .AsNoTracking()
            .Where(product => productIds.Contains(product.Id) && product.ProductRoot.IsDigitalProduct)
            .Select(product => product.Id)
            .ToListAsync(ct);
        return claimed.LineItems
            .Where(line => line is { ProductId: not null, WarehouseId: not null, Quantity: > 0 } && !digitalIds.Contains(line.ProductId.Value))
            .Select(line => new StockHold(line.ProductId!.Value, line.WarehouseId!.Value, line.Quantity))
            .ToList();
    }
}
