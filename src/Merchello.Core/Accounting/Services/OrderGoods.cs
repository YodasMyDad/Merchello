using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The one place that works out what an order has reserved. The stock record only holds a total for all orders, so every
/// release and every departure must be worked out from the order itself:
/// reserved = ordered - left stock - given up after a parcel came back - never reserved (<see cref="UnreservedStock"/>).
/// A line that never reserves (<see cref="HoldsStock"/>) has nothing reserved.
/// </summary>
/// <remarks>
/// A snapshot: take a new one after the order changed. Says nothing about a cancelled order, which has given everything back.
/// </remarks>
internal sealed class OrderGoods
{
    private readonly Order _order;
    private readonly IReadOnlyList<LineItem> _lines;
    private readonly Dictionary<Guid, List<BundlePart>> _bundles;
    private readonly Dictionary<Guid, Dictionary<Guid, int>> _sentParts;
    private readonly Dictionary<string, OrderGood> _goods = new(StringComparer.Ordinal);

    private OrderGoods(
        Order order,
        IReadOnlyList<LineItem> lines,
        Dictionary<Guid, List<BundlePart>> bundles,
        Shipment? without = null,
        IReadOnlyDictionary<Guid, int>? withUnits = null)
    {
        _order = order;
        _lines = lines;
        _bundles = bundles;
        _sentParts = OrderParcels.GetSentParts(order);

        var taken = (order.Shipments ?? [])
            .Where(parcel => parcel.Status != ShipmentStatus.Cancelled && parcel.Id != without?.Id)
            .SelectMany(parcel => OrderParcels.GetTaken(parcel, lines, bundles))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Value), StringComparer.Ordinal);
        AssignOldParcels(taken);

        var byStatus = FulfilmentService.GetTakenByStatus(order, lines, bundles);
        var released = FulfilmentService.ReadQuantities(order, FulfilmentService.ReleasedQuantitiesExtendedDataKey);
        var neverReserved = UnreservedStock.Get(order);
        foreach (var line in lines)
        {
            foreach (var (productId, perUnit) in GetParts(line))
            {
                var key = OrderParcels.BuildKey(line.Id, productId);
                var ordered = line.Quantity * perUnit;
                var left = Math.Max(
                    taken.GetValueOrDefault(key) + (withUnits?.GetValueOrDefault(line.Id) ?? 0) * perUnit,
                    byStatus.GetValueOrDefault(key));
                var notReserved = Math.Max(0, released.GetValueOrDefault(key)) + neverReserved.GetValueOrDefault(line.Id) * perUnit;
                var reserved = HoldsStock(line) ? Math.Max(0, ordered - left - notReserved) : 0;
                _goods[key] = new OrderGood(line.Id, productId, perUnit, ordered, left, reserved);
            }
        }
    }

    /// <summary>
    /// By line and product, see <see cref="OrderParcels.BuildKey"/>.
    /// </summary>
    public IReadOnlyDictionary<string, OrderGood> All => _goods;

    /// <summary>
    /// Whether an order reserves stock for this line. Not for a custom line or a gift card, also when it names a product:
    /// checkout ships neither. Such a line never waits for stock.
    /// </summary>
    public static bool HoldsStock(LineItem line) => HasGoods(line) && line.LineItemType != LineItemType.Custom;

    /// <summary>
    /// Whether goods left without a parcel, were given up, were never reserved, or are parts of a bundle whose other parts
    /// are still there. The goods of any other order are simply reserved until a parcel takes them. Needs the line items
    /// and shipments.
    /// </summary>
    public static bool HasStockRecords(Order order) =>
        UnreservedStock.Has(order) ||
        (order.LineItems ?? []).Any(line => HasGoods(line) && !HoldsStock(line)) ||
        order.ExtendedData.ContainsKey(FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey) ||
        order.ExtendedData.ContainsKey(FulfilmentService.ReleasedQuantitiesExtendedDataKey) ||
        (order.Shipments ?? []).Any(parcel => parcel.ExtendedData.ContainsKey(OrderParcels.BundleComponentsKey));

    /// <summary>
    /// Needs the line items and shipments of the order.
    /// </summary>
    public static async Task<OrderGoods> LoadAsync(MerchelloDbContext db, Order order, CancellationToken ct) =>
        (await LoadAsync(db, [order], ct))[order.Id];

    /// <summary>
    /// For many orders at once, with one query for the products. Needs their line items and shipments.
    /// </summary>
    public static async Task<Dictionary<Guid, OrderGoods>> LoadAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Order> orders,
        CancellationToken ct)
    {
        var known = orders.ToDictionary(order => order.Id, FulfilmentService.ReadBundleContents);
        var productIds = orders
            .SelectMany(order => GetLines(order)
                .Select(line => line.ProductId!.Value)
                .Where(id => !known[order.Id].ContainsKey(id)))
            .Distinct()
            .ToList();
        var bundles = await LoadBundlesAsync(db, productIds, ct);
        return orders.ToDictionary(
            order => order.Id,
            order => new OrderGoods(
                order,
                GetLines(order),
                GetLines(order)
                    .Select(line => line.ProductId!.Value)
                    .Distinct()
                    .ToDictionary(id => id, id => known[order.Id].GetValueOrDefault(id) ?? bundles.GetValueOrDefault(id) ?? [])));
    }

    /// <summary>
    /// With contents of bundles that were looked up before.
    /// </summary>
    public static OrderGoods Create(Order order, Dictionary<Guid, List<BundlePart>> bundles) => new(order, GetLines(order), bundles);

    /// <summary>
    /// The same order as it is now.
    /// </summary>
    public OrderGoods Refresh() => new(_order, _lines, _bundles);

    /// <summary>
    /// The order without this parcel.
    /// </summary>
    public OrderGoods Without(Shipment parcel) => new(_order, _lines, _bundles, without: parcel);

    /// <summary>
    /// The order with one more parcel that holds these units per line.
    /// </summary>
    public OrderGoods WithParcel(IReadOnlyDictionary<Guid, int> units) => new(_order, _lines, _bundles, withUnits: units);

    /// <summary>
    /// What a parcel took from stock, by line and product.
    /// </summary>
    public Dictionary<string, int> GetTaken(Shipment parcel) => OrderParcels.GetTaken(parcel, _lines, _bundles);

    /// <summary>
    /// What the parcels hold that never left stock, because it could not be taken or because the order was cancelled.
    /// </summary>
    public Dictionary<string, int> GetNotTaken() => OrderParcels.GetNotTaken(_order, _lines, _bundles);

    /// <summary>
    /// What to give back when the order is cancelled: whole units of a product or bundle, or parts of a bundle when only
    /// some of its parts have left.
    /// </summary>
    /// <param name="onlyParts">
    /// Never name a bundle, but its parts. The bundle in the catalogue may have other parts by now than this order reserved.
    /// </param>
    public IEnumerable<(Guid LineId, Guid ProductId, int Quantity)> GetReservations(bool onlyParts = false)
    {
        foreach (var line in _lines)
        {
            var goods = GetGoods(line);
            var units = goods.Min(good => good.Reserved / good.PerUnit);
            if (!onlyParts && goods.All(good => good.Reserved == units * good.PerUnit))
            {
                if (units > 0)
                {
                    yield return (line.Id, line.ProductId!.Value, units);
                }

                continue;
            }

            foreach (var good in goods.Where(good => good.Reserved > 0))
            {
                yield return (line.Id, good.ProductId, good.Reserved);
            }
        }
    }

    /// <summary>
    /// How many units of each line have a reservation, counting a unit of which only some parts are reserved.
    /// </summary>
    public IEnumerable<KeyValuePair<Guid, int>> GetReservedUnits() =>
        _lines.Select(line => KeyValuePair.Create(
            line.Id,
            GetGoods(line).Max(good => (good.Reserved + good.PerUnit - 1) / good.PerUnit)));

    private List<OrderGood> GetGoods(LineItem line) =>
        GetParts(line).Select(part => _goods[OrderParcels.BuildKey(line.Id, part.ProductId)]).ToList();

    /// <summary>
    /// Orders sent by earlier versions did not record what was in a bundle, and it may have been changed since. The parts
    /// that their parcels hold were in it.
    /// </summary>
    private IEnumerable<(Guid ProductId, int PerUnit)> GetParts(LineItem line)
    {
        var parts = _bundles.GetValueOrDefault(line.ProductId!.Value) ?? [];
        if (_sentParts.GetValueOrDefault(line.Id) is not { Count: > 0 } sent)
        {
            return parts.Count > 0 ? parts.Select(part => (part.ProductId, part.Quantity)) : [(line.ProductId.Value, 1)];
        }

        return parts.Select(part => part.ProductId)
            .Union(sent.Keys)
            .Select(id => (id, Math.Max(
                parts.Where(part => part.ProductId == id).Sum(part => part.Quantity),
                (sent.GetValueOrDefault(id) + line.Quantity - 1) / line.Quantity)));
    }

    /// <summary>
    /// Parcels from old versions do not say which order line they belong to, so they count for the product.
    /// </summary>
    private void AssignOldParcels(Dictionary<string, int> taken)
    {
        var lineIds = _lines.Select(line => line.Id).ToHashSet();
        foreach (var (key, quantity) in taken.ToList())
        {
            var (lineId, productId) = OrderParcels.ParseKey(key);
            if (lineIds.Contains(lineId))
            {
                continue;
            }

            var left = quantity;
            foreach (var line in _lines)
            {
                foreach (var part in GetParts(line).Where(part => part.ProductId == productId))
                {
                    var lineKey = OrderParcels.BuildKey(line.Id, productId);
                    var units = Math.Min(left, Math.Max(0, line.Quantity * part.PerUnit - taken.GetValueOrDefault(lineKey)));
                    taken[lineKey] = taken.GetValueOrDefault(lineKey) + units;
                    left -= units;
                }
            }
        }
    }

    private static List<LineItem> GetLines(Order order) =>
        (order.LineItems ?? []).Where(line => HasGoods(line) && line.Quantity > 0).ToList();

    // A custom line can still be sent, and then it takes items that nobody has reserved.
    private static bool HasGoods(LineItem line) =>
        line.ProductId.HasValue &&
        line.LineItemType != LineItemType.GiftCard &&
        line.ExtendedData.GetValueOrDefault(Constants.ExtendedDataKeys.IsDigital)?.UnwrapJsonElement() is not (true or "true" or "True");

    private static async Task<Dictionary<Guid, List<BundlePart>>> LoadBundlesAsync(
        MerchelloDbContext db,
        List<Guid> productIds,
        CancellationToken ct)
    {
        Dictionary<Guid, List<BundlePart>> bundles = [];
        foreach (var batch in productIds.Chunk(500))
        {
            var bundleIds = await db.Products
                .Where(p => batch.Contains(p.Id) && p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                .Select(p => p.Id)
                .ToListAsync(ct);
            foreach (var bundleId in bundleIds)
            {
                bundles[bundleId] = (await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, bundleId, ct))
                    .Select(part => new BundlePart(part.ComponentProductId, string.Empty, part.Quantity))
                    .ToList();
            }
        }

        return bundles;
    }
}
