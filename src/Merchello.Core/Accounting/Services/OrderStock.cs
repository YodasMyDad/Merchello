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
    public static async Task<OrderStockNeeds> GetNeedsAsync(MerchelloDbContext db, Order order, CancellationToken ct) =>
        GetNeeds(await OrderGoods.LoadAsync(db, order, ct), order);

    private static OrderStockNeeds GetNeeds(OrderGoods goods, Order order)
    {
        var needs = new OrderStockNeeds([], []);
        var unreserved = UnreservedStock.Get(order);
        foreach (var good in goods.All.Values)
        {
            if (good.Reserved > 0)
            {
                needs.Reserved[good.ProductId] = needs.Reserved.GetValueOrDefault(good.ProductId) + good.Reserved;
            }

            var lacking = Math.Min(good.Open - good.Reserved, unreserved.GetValueOrDefault(good.LineId) * good.PerUnit);
            if (lacking > 0)
            {
                needs.Unreserved[good.ProductId] = needs.Unreserved.GetValueOrDefault(good.ProductId) + lacking;
            }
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
        var others = await GetReservedAsync(
            db,
            db.Orders.Where(o => o.Id != order.Id && o.WarehouseId == order.WarehouseId),
            unclear.Keys,
            ct);
        return unclear.Any(item =>
        {
            var row = stock[item.Key];
            var (ahead, waiting) = others.GetValueOrDefault(item.Key);
            var reserved = Math.Max(0, row.ReservedStock - waiting);
            var own = Math.Clamp(reserved - ahead, 0, item.Value);
            return row.Stock - (reserved - own) < item.Value;
        });
    }

    /// <summary>
    /// Open orders that these fulfilment provider configurations have received.
    /// </summary>
    public static IQueryable<Order> GetOrdersAtProvider(MerchelloDbContext db, IReadOnlyCollection<Guid> configurationIds) =>
        db.Orders.Where(o =>
            HoldingStock.Contains(o.Status) &&
            o.FulfilmentProviderConfigurationId.HasValue &&
            configurationIds.Contains(o.FulfilmentProviderConfigurationId.Value) &&
            o.FulfilmentProviderReference != null &&
            o.FulfilmentProviderReference != string.Empty);

    /// <summary>
    /// What each of these orders has reserved, on its own and in bundles, without the orders that wait for stock.
    /// </summary>
    /// <param name="onlyProductId">Null for all products.</param>
    public static async Task<List<OrderReservation>> GetReservedAtProviderAsync(
        MerchelloDbContext db,
        IQueryable<Order> orders,
        Guid? onlyProductId,
        CancellationToken ct)
    {
        List<OrderReservation> reservations = [];
        foreach (var (order, needs) in await LoadNeedsAsync(db, orders, onlyProductId.HasValue ? [onlyProductId.Value] : null, ct))
        {
            if (order.Status != OrderStatus.AwaitingStock)
            {
                reservations.AddRange(needs.Reserved.Select(item => new OrderReservation(order.Id, order.WarehouseId, item.Key, item.Value)));
            }
        }

        return reservations;
    }

    /// <summary>
    /// What the cancelled ones of these orders had not sent yet. They have given it back.
    /// </summary>
    public static async Task<List<OrderReservation>> GetCancelledGoodsAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> orderIds,
        Guid? onlyProductId,
        CancellationToken ct)
    {
        var orders = await db.Orders
            .AsNoTracking()
            .Include(o => o.LineItems)
            .Include(o => o.Shipments)
            .AsSplitQuery()
            .Where(o => orderIds.Contains(o.Id) && o.Status == OrderStatus.Cancelled)
            .ToListAsync(ct);
        var goods = await OrderGoods.LoadAsync(db, orders, ct);
        return orders
            .SelectMany(order => goods[order.Id].All.Values
                .Where(good => good.Open > 0 && (onlyProductId == null || good.ProductId == onlyProductId))
                .Select(good => new OrderReservation(order.Id, order.WarehouseId, good.ProductId, good.Open)))
            .ToList();
    }

    /// <summary>
    /// What these orders have reserved of the products, on their own and in bundles.
    /// </summary>
    private static async Task<Dictionary<Guid, (int Ahead, int Waiting)>> GetReservedAsync(
        MerchelloDbContext db,
        IQueryable<Order> candidates,
        IEnumerable<Guid> productIds,
        CancellationToken ct)
    {
        Dictionary<Guid, (int Ahead, int Waiting)> reserved = [];
        foreach (var (other, needs) in await LoadNeedsAsync(db, candidates.Where(o => HoldingStock.Contains(o.Status)), productIds, ct))
        {
            foreach (var (productId, quantity) in needs.Reserved)
            {
                var (ahead, waiting) = reserved.GetValueOrDefault(productId);
                reserved[productId] = other.Status == OrderStatus.AwaitingStock
                    ? (ahead, waiting + quantity)
                    : (ahead + quantity, waiting);
            }
        }

        return reserved;
    }

    /// <summary>
    /// Reads the orders of open invoices that contain one of these products, also in a bundle, or all when none are given.
    /// </summary>
    private static async Task<List<(Order Order, OrderStockNeeds Needs)>> LoadNeedsAsync(
        MerchelloDbContext db,
        IQueryable<Order> candidates,
        IEnumerable<Guid>? productIds,
        CancellationToken ct)
    {
        if (productIds != null)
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
            candidates = candidates.Where(o => o.LineItems!.Any(li => li.ProductId.HasValue && ids.Contains(li.ProductId.Value)));
        }

        var orders = await candidates
            .AsNoTracking()
            .Include(o => o.LineItems)
            .Include(o => o.Shipments)
            .AsSplitQuery()
            .ToListAsync(ct);

        // Read separately: joined to the orders it can deadlock with an invoice edit on SQL Server.
        HashSet<Guid> closedInvoiceIds = [];
        foreach (var invoiceIds in orders.Select(o => o.InvoiceId).Distinct().Chunk(500))
        {
            closedInvoiceIds.UnionWith(await db.Invoices
                .Where(i => invoiceIds.Contains(i.Id) && (i.IsDeleted || i.IsCancelled))
                .Select(i => i.Id)
                .ToListAsync(ct));
        }

        orders.RemoveAll(o => closedInvoiceIds.Contains(o.InvoiceId));
        var goods = await OrderGoods.LoadAsync(db, orders, ct);
        return orders.Select(order => (order, GetNeeds(goods[order.Id], order))).ToList();
    }
}
