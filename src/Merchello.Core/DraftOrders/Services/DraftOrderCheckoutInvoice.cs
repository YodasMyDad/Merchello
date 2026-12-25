using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// The unpaid order that the buyer's checkout made for a draft order. It ends when staff change the draft order or make
/// the order themselves. Ask <see cref="DraftOrderCheckoutGuard"/> first whether that is allowed.
/// </summary>
internal static class DraftOrderCheckoutInvoice
{
    /// <summary>
    /// Cancels the invoice with its orders, so that it cannot be paid any more.
    /// </summary>
    /// <returns>
    /// The stock it held, to give back once the write is saved, and the orders with the status they had, to announce then.
    /// </returns>
    public static async Task<(List<StockHold> Stock, List<(Order Order, OrderStatus Before)> Orders)> CancelAsync(
        MerchelloDbContext db, Invoice invoice, string reason, CancellationToken ct)
    {
        var stock = await GetStockAsync(db, invoice, ct);
        var nowUtc = DateTime.UtcNow;
        invoice.IsCancelled = true;
        invoice.CancellationReason = reason;
        invoice.DateCancelled = nowUtc;
        invoice.DateUpdated = nowUtc;

        List<(Order Order, OrderStatus Before)> orders = [];
        foreach (var order in GetOpenOrders(invoice))
        {
            orders.Add((order, order.Status));
            OrderHoldState.SetStatus(order, OrderStatus.Cancelled);
            order.CancellationReason = reason;
            order.CancelledDate = nowUtc;
            order.DateUpdated = nowUtc;
        }

        return (stock, orders);
    }

    /// <summary>The stock that is reserved for the invoice, by product and warehouse. Needs the orders and their lines.</summary>
    public static async Task<List<StockHold>> GetStockAsync(MerchelloDbContext db, Invoice? invoice, CancellationToken ct)
    {
        List<StockHold> stock = [];
        foreach (var order in GetOpenOrders(invoice).Where(order => order.WarehouseId != Guid.Empty))
        {
            var lines = (order.LineItems ?? []).ToDictionary(line => line.Id);
            stock.AddRange((await InvoiceService.CollectOrderStockReleasesAsync(db, order, ct))
                .Select(item => new StockHold(item.ProductId, item.WarehouseId, item.Quantity, lines[item.LineItemId].GetIsBackorder())));
        }

        return stock
            .GroupBy(hold => (hold.ProductId, hold.WarehouseId))
            .Select(holds => new StockHold(
                holds.Key.ProductId, holds.Key.WarehouseId, holds.Sum(hold => hold.Quantity), holds.Any(hold => hold.IsBackordered)))
            .OrderBy(hold => hold.ProductId)
            .ThenBy(hold => hold.WarehouseId)
            .ToList();
    }

    /// <summary>Whether a line is a download, which has no stock.</summary>
    public static bool IsDigital(IReadOnlyDictionary<string, object> lineData) =>
        lineData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var value) &&
        value.UnwrapJsonElement() is true or "true" or "True";

    private static IEnumerable<Order> GetOpenOrders(Invoice? invoice) =>
        (invoice?.Orders ?? []).Where(order => order.Status != OrderStatus.Cancelled);
}
