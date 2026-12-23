using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Decides whether the stock an order needs is really there for it. Items reserved for somebody else never count,
/// whatever that other order is doing.
/// </summary>
internal static class OrderStock
{
    // A partly shipped order still holds the rest of its items.
    private static readonly OrderStatus[] HoldingStock =
    [
        OrderStatus.Pending, OrderStatus.AwaitingStock, OrderStatus.ReadyToFulfill, OrderStatus.Processing,
        OrderStatus.PartiallyShipped, OrderStatus.OnHold, OrderStatus.FulfilmentFailed
    ];

    /// <summary>
    /// Items nobody has reserved.
    /// </summary>
    public static int GetFree(ProductWarehouse stock) => Math.Max(0, stock.Stock - Math.Max(0, stock.ReservedStock));

    /// <summary>
    /// Whether an order with nothing reserved can have all these items now. A product without stock tracking, or without
    /// a stock record in this warehouse, takes nothing from anybody.
    /// </summary>
    public static bool CanReserve(IReadOnlyDictionary<Guid, int> needed, IReadOnlyDictionary<Guid, ProductWarehouse> stock) =>
        needed.All(item => !stock.TryGetValue(item.Key, out var row) || !row.TrackStock || GetFree(row) >= item.Value);

    /// <summary>
    /// What the order still needs, with bundles split into their components. Needs its line items and shipments loaded.
    /// </summary>
    public static async Task<OrderStockNeeds> GetNeedsAsync(MerchelloDbContext db, Order order, CancellationToken ct)
    {
        var needs = new OrderStockNeeds([], []);
        foreach (var item in await InvoiceService.CollectOrderStockReleasesAsync(db, order, ct))
        {
            await AddAsync(db, needs.Reserved, item.ProductId, item.Quantity, ct);
        }

        var unreserved = UnreservedStock.Get(order);
        foreach (var line in (order.LineItems ?? []).Where(li => li.ProductId.HasValue && unreserved.ContainsKey(li.Id)))
        {
            await AddAsync(db, needs.Unreserved, line.ProductId!.Value, unreserved[line.Id], ct);
        }

        return needs;
    }

    /// <summary>
    /// Whether more is reserved of this line's product than the warehouse has, so that its newest reservation has to wait.
    /// </summary>
    public static async Task<bool> IsBackorderedAsync(MerchelloDbContext db, Guid warehouseId, LineItem line, CancellationToken ct)
    {
        Dictionary<Guid, int> needed = [];
        await AddAsync(db, needed, line.ProductId!.Value, line.Quantity, ct);
        var productIds = needed.Keys.ToList();
        return await db.ProductWarehouses.AnyAsync(
            pw => pw.WarehouseId == warehouseId && productIds.Contains(pw.ProductId) && pw.TrackStock && pw.ReservedStock > pw.Stock,
            ct);
    }

    private static async Task AddAsync(
        MerchelloDbContext db,
        Dictionary<Guid, int> target,
        Guid productId,
        int quantity,
        CancellationToken ct)
    {
        var components = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, productId, ct);
        if (components.Count == 0)
        {
            target[productId] = target.GetValueOrDefault(productId) + quantity;
        }

        foreach (var component in components)
        {
            target[component.ComponentProductId] =
                target.GetValueOrDefault(component.ComponentProductId) + component.Quantity * quantity;
        }
    }

    /// <summary>
    /// Whether the warehouse lacks items for this order once everybody else has what is reserved for them. Orders that
    /// wait for stock come after it. Needs its line items and shipments loaded.
    /// </summary>
    public static async Task<bool> IsShortAsync(MerchelloDbContext db, Order order, CancellationToken ct)
    {
        var needs = await GetNeedsAsync(db, order, ct);
        var productIds = needs.Reserved.Keys.Union(needs.Unreserved.Keys).ToList();
        var stock = await db.ProductWarehouses
            .AsNoTracking()
            .Where(pw => pw.WarehouseId == order.WarehouseId && productIds.Contains(pw.ProductId))
            .ToDictionaryAsync(pw => pw.ProductId, ct);
        if (!CanReserve(needs.Unreserved, stock))
        {
            return true;
        }

        // With this much free stock it does not matter which part of the reserved stock is this order's.
        var unclear = needs.Reserved
            .Where(item => stock.TryGetValue(item.Key, out var row) && row.TrackStock && GetFree(row) < item.Value)
            .ToDictionary();
        if (unclear.Count == 0)
        {
            return false;
        }

        // Reserved stock does not say who it is for. A subscription renewal is held without a reservation or any mark,
        // so what the other orders need tells how much is left for this one.
        var others = await GetReservedByOthersAsync(db, order, unclear.Keys, ct);
        return unclear.Any(item =>
        {
            var row = stock[item.Key];
            var (ahead, waiting) = others.GetValueOrDefault(item.Key);
            var reserved = Math.Max(0, row.ReservedStock - waiting);
            var own = Math.Clamp(reserved - ahead, 0, item.Value);
            return row.Stock - (reserved - own) < item.Value;
        });
    }

    private static async Task<Dictionary<Guid, (int Ahead, int Waiting)>> GetReservedByOthersAsync(
        MerchelloDbContext db,
        Order order,
        IEnumerable<Guid> productIds,
        CancellationToken ct)
    {
        var sellableIds = productIds.ToHashSet();
        var added = sellableIds.ToList();
        while (added.Count > 0)
        {
            var bundles = await db.ProductBundleComponents
                .Where(c => added.Contains(c.ComponentProductId))
                .Select(c => c.BundleProductId)
                .Distinct()
                .ToListAsync(ct);
            added = bundles.Where(sellableIds.Add).ToList();
        }

        var ids = sellableIds.ToList();
        var orders = await db.Orders
            .AsNoTracking()
            .Include(o => o.LineItems)
            .Include(o => o.Shipments)
            .AsSplitQuery()
            .Where(o => o.Id != order.Id &&
                        o.WarehouseId == order.WarehouseId &&
                        HoldingStock.Contains(o.Status) &&
                        o.LineItems!.Any(li => li.ProductId.HasValue && ids.Contains(li.ProductId.Value)))
            .ToListAsync(ct);

        // Read separately: joined to the orders it can deadlock with an invoice edit on SQL Server.
        var invoiceIds = orders.Select(o => o.InvoiceId).Distinct().ToList();
        var closedInvoiceIds = await db.Invoices
            .Where(i => invoiceIds.Contains(i.Id) && (i.IsDeleted || i.IsCancelled))
            .Select(i => i.Id)
            .ToListAsync(ct);

        Dictionary<Guid, (int Ahead, int Waiting)> reserved = [];
        foreach (var other in orders.Where(o => !closedInvoiceIds.Contains(o.InvoiceId)))
        {
            foreach (var (productId, quantity) in (await GetNeedsAsync(db, other, ct)).Reserved)
            {
                var (ahead, waiting) = reserved.GetValueOrDefault(productId);
                reserved[productId] = other.Status == OrderStatus.AwaitingStock
                    ? (ahead, waiting + quantity)
                    : (ahead + quantity, waiting);
            }
        }

        return reserved;
    }
}
