using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// What a parcel that staff make, cancel or delete changes in stock, for an order whose goods are not simply reserved
/// until a parcel takes them (see <see cref="OrderGoods.HasStockRecords"/>).
/// </summary>
internal static class ShipmentStock
{
    /// <summary>
    /// What a new parcel with these units per line takes, by line. Goods that already left with a "shipped" status are not
    /// taken again, and goods without a reservation are marked so that they do not use what others have reserved.
    /// </summary>
    public static async Task<Dictionary<Guid, List<AllocateStockItem>>> GetNeededAsync(
        MerchelloDbContext db,
        Order order,
        IReadOnlyDictionary<Guid, int> units,
        CancellationToken ct)
    {
        var before = await OrderGoods.LoadAsync(db, order, ct);
        var after = before.WithParcel(units);
        return before.All
            .Select(item => (Before: item.Value, After: after.All[item.Key]))
            .Where(item => item.After.Taken > item.Before.Taken)
            .GroupBy(item => item.Before.LineId)
            .ToDictionary(
                line => line.Key,
                line => line
                    .Select(item =>
                    {
                        var quantity = item.After.Taken - item.Before.Taken;
                        return new AllocateStockItem
                        {
                            ProductId = item.Before.ProductId,
                            Quantity = quantity,
                            UnreservedQuantity = quantity - Math.Min(quantity, item.Before.Reserved - item.After.Reserved)
                        };
                    })
                    .ToList());
    }

    /// <summary>
    /// Records on the order that this parcel is gone. Call it with the goods from before the parcel changed, and save it
    /// with that change.
    /// </summary>
    /// <returns>
    /// What comes back: the part that the order needs again and keeps reserved, and the part that is free for everybody.
    /// </returns>
    public static (List<StockItem> Reserved, List<StockItem> Free) TakeBack(OrderGoods before, Order order, Shipment parcel)
    {
        var returned = before.GetTaken(parcel);
        if (order.ExtendedData.ContainsKey(FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey))
        {
            // What the parcel took comes back, so it no longer counts as taken by the status.
            FulfilmentService.SaveQuantities(
                order,
                FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey,
                before.All.ToDictionary(
                    item => item.Key,
                    item => Math.Max(0, item.Value.Taken - returned.GetValueOrDefault(item.Key)),
                    StringComparer.Ordinal));
        }

        var after = before.Without(parcel);
        List<StockItem> reserved = [];
        List<StockItem> free = [];
        foreach (var (key, quantity) in returned)
        {
            var (lineId, productId) = OrderParcels.ParseKey(key);
            var needed = after.All.TryGetValue(key, out var good) ? good.Reserved - before.All[key].Reserved : 0;
            var toReserve = Math.Clamp(needed, 0, quantity);
            if (toReserve > 0)
            {
                reserved.Add(new StockItem(productId, toReserve, lineId));
            }

            if (quantity > toReserve)
            {
                free.Add(new StockItem(productId, quantity - toReserve, lineId));
            }
        }

        return (reserved, free);
    }

    internal readonly record struct StockItem(Guid ProductId, int Quantity, Guid LineId);
}
