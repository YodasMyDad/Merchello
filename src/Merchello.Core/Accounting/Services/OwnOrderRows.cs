using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Reads the rows of one invoice, and touches no row of any other.
/// </summary>
/// <remarks>
/// Use this after <see cref="OrderRowLock"/> locked an invoice and its orders exclusively. With few rows in a table, SQL
/// Server reads all of them for a normal query. It then waits for an order that another cancellation has locked, while
/// that one waits for ours. FORCESEEK leaves it only the index on the invoice or the order. SQLite has one writer at a time.
/// </remarks>
internal static class OwnOrderRows
{
    /// <summary>
    /// Loads the order with its invoice, line items and shipments, all tracked.
    /// </summary>
    public static async Task<Order?> LoadOrderAsync(MerchelloDbContext db, Guid orderId, CancellationToken ct)
    {
        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order != null)
        {
            order.Invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == order.InvoiceId, ct);
            await LoadDetailsAsync(db, order, ct);
        }

        return order;
    }

    /// <summary>
    /// Loads the orders of a tracked invoice with their line items and shipments, all tracked.
    /// </summary>
    public static async Task LoadOrdersAsync(MerchelloDbContext db, Invoice invoice, CancellationToken ct)
    {
        var orders = await (OrderRowLock.IsSqlServer(db)
            ? db.Orders.FromSql($"SELECT * FROM [merchelloOrders] WITH (FORCESEEK) WHERE [InvoiceId] = {invoice.Id}")
            : db.Orders.Where(o => o.InvoiceId == invoice.Id)).ToListAsync(ct);
        invoice.Orders ??= [];
        foreach (var order in orders)
        {
            await LoadDetailsAsync(db, order, ct);
        }
    }

    public static IQueryable<Shipment> GetShipments(MerchelloDbContext db, Guid orderId) =>
        OrderRowLock.IsSqlServer(db)
            ? db.Shipments.FromSql($"SELECT * FROM [merchelloShipments] WITH (FORCESEEK) WHERE [OrderId] = {orderId}")
            : db.Shipments.Where(s => s.OrderId == orderId);

    public static IQueryable<Payment> GetPayments(MerchelloDbContext db, Guid invoiceId) =>
        OrderRowLock.IsSqlServer(db)
            ? db.Payments.FromSql($"SELECT * FROM [merchelloPayments] WITH (FORCESEEK) WHERE [InvoiceId] = {invoiceId}")
            : db.Payments.Where(p => p.InvoiceId == invoiceId);

    private static async Task LoadDetailsAsync(MerchelloDbContext db, Order order, CancellationToken ct)
    {
        // EF Core puts the tracked rows in the collections of the order
        await (OrderRowLock.IsSqlServer(db)
            ? db.LineItems.FromSql($"SELECT * FROM [merchelloLineItems] WITH (FORCESEEK) WHERE [OrderId] = {order.Id}")
            : db.LineItems.Where(li => li.OrderId == order.Id)).LoadAsync(ct);
        await GetShipments(db, order.Id).LoadAsync(ct);
        order.LineItems ??= [];
        order.Shipments ??= [];
    }
}
