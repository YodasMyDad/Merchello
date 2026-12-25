using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Goods that leave because the order is called shipped or completed, by the provider or by staff, while no parcel holds
/// them. They leave stock once: the order records them, and a parcel that is made later does not take them again.
/// </summary>
internal sealed class StatusStock(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInventoryService inventoryService,
    ILogger logger)
{
    /// <summary>
    /// Whether this change says that everything has left.
    /// </summary>
    public static bool LetsGoodsLeave(OrderStatus from, OrderStatus to) =>
        to is OrderStatus.Shipped or OrderStatus.Completed && from is not (OrderStatus.Shipped or OrderStatus.Completed);

    /// <summary>
    /// Records on the order that everything has left. Save it with the status, and take the result from stock afterwards.
    /// Needs the line items and shipments of the order.
    /// </summary>
    public static async Task<IReadOnlyList<OrderGood>> RecordAsync(MerchelloDbContext db, Order order, CancellationToken ct)
    {
        var goods = (await FulfilmentService.LoadGoodsAsync(db, order, ct)).All;
        if (order.WarehouseId == Guid.Empty || goods.Values.All(good => good.Open == 0))
        {
            return [];
        }

        // The total for the line, with what earlier shipments took: a shipment compares its own total with it.
        FulfilmentService.SaveQuantities(
            order,
            FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey,
            goods.ToDictionary(item => item.Key, item => item.Value.Taken + item.Value.Open, StringComparer.Ordinal));
        return goods.Values.Where(good => good.Open > 0).ToList();
    }

    /// <summary>
    /// The goods whose stock is tracked, and the name of the first product of which there is not enough. A line that never
    /// reserves, such as a custom one, does not count: it takes what is free.
    /// </summary>
    public static async Task<(IReadOnlyList<OrderGood> Tracked, string? Short)> CheckAsync(
        MerchelloDbContext db,
        Order order,
        IReadOnlyList<OrderGood> leaving,
        CancellationToken ct)
    {
        var productIds = leaving.Select(good => good.ProductId).Distinct().ToList();
        var stock = await db.ProductWarehouses
            .AsNoTracking()
            .Include(row => row.Product)
            .Where(row => row.WarehouseId == order.WarehouseId && productIds.Contains(row.ProductId) && row.TrackStock)
            .ToDictionaryAsync(row => row.ProductId, ct);
        var tracked = leaving.Where(good => stock.ContainsKey(good.ProductId)).ToList();
        var holdingLineIds = (order.LineItems ?? []).Where(OrderGoods.HoldsStock).Select(line => line.Id).ToHashSet();
        var shortOf = tracked
            .Where(good => holdingLineIds.Contains(good.LineId))
            .GroupBy(good => good.ProductId)
            .FirstOrDefault(goods =>
                stock[goods.Key].Stock < goods.Sum(good => good.Open) ||
                OrderStock.GetFree(stock[goods.Key]) < goods.Sum(good => good.Open - good.Reserved));
        return (tracked, shortOf == null ? null : stock[shortOf.Key].Product.Name ?? "a product");
    }

    /// <summary>
    /// Takes the goods from stock, after the status was saved. What cannot be taken stays reserved for the order.
    /// </summary>
    /// <returns>Whether everything was taken.</returns>
    public async Task<bool> TakeAsync(Order order, IReadOnlyList<OrderGood> leaving, OrderStatus status)
    {
        List<OrderGood> failed = [];
        foreach (var good in leaving)
        {
            try
            {
                var result = await FulfilmentService.AllocateAsync(
                    inventoryService,
                    order.WarehouseId,
                    [new AllocateStockItem { ProductId = good.ProductId, Quantity = good.Open, UnreservedQuantity = good.Open - good.Reserved }]);
                if (!result.ResultObject)
                {
                    failed.Add(good);
                    logger.LogWarning(
                        "Failed to allocate remaining stock for status-only {Status} order {OrderId} line item {LineItemId}: {Error}",
                        status, order.Id, good.LineId, result.Messages.FirstOrDefault()?.Message);
                }
            }
            catch (Exception ex)
            {
                failed.Add(good);
                logger.LogError(
                    ex,
                    "Error allocating remaining stock for status-only {Status} order {OrderId} line item {LineItemId}",
                    status, order.Id, good.LineId);
            }
        }

        if (failed.Count > 0)
        {
            await ForgetAsync(order.Id, failed);
        }

        return failed.Count == 0;
    }

    private async Task ForgetAsync(Guid orderId, IReadOnlyList<OrderGood> failed)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);
            var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, CancellationToken.None);
            if (order == null)
            {
                return false;
            }

            var recorded = FulfilmentService.ReadQuantities(order, FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey);
            foreach (var good in failed)
            {
                var key = OrderParcels.BuildKey(good.LineId, good.ProductId);
                recorded[key] = recorded.GetValueOrDefault(key) - good.Open;
            }

            FulfilmentService.SaveQuantities(order, FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey, recorded);
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        });
        scope.Complete();
    }
}
