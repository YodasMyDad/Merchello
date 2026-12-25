using System.Runtime.CompilerServices;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Locks an order for a status change on every node: always the invoice first, then the order, the same as an invoice
/// edit saves them. Taking them the other way round deadlocks on SQL Server.
/// </summary>
/// <remarks>
/// These are update locks. Other writers wait for them, but a query that joins orders and invoices does not. It can hold
/// one of the two while it waits for the other. So work that changes an order long before its invoice first takes both
/// exclusively, in one command. A query can still, rarely, deadlock with a save in between: try it again. A write scope on
/// SQLite already keeps every other writer out.
/// </remarks>
internal static class OrderRowLock
{
    /// <summary>
    /// Call first in a write scope, before reading the order, so a change made at the same moment is either seen here
    /// or waits for this one.
    /// </summary>
    /// <param name="db">The context of the write scope.</param>
    /// <param name="orderId">The order.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="changesOrderFirst">See <see cref="AcquireInvoiceAsync"/>.</param>
    public static async Task AcquireAsync(MerchelloDbContext db, Guid orderId, CancellationToken ct, bool changesOrderFirst = false)
    {
        if (!IsSqlServer(db))
        {
            return;
        }

        // The invoice of an order never changes, so this may be read before the locks.
        var invoiceId = await db.Orders
            .Where(o => o.Id == orderId)
            .Select(o => o.InvoiceId)
            .FirstOrDefaultAsync(ct);

        await AcquireInvoiceAsync(db, invoiceId, ct, changesOrderFirst);
        if (!changesOrderFirst)
        {
            await AcquireOrderAsync(db, orderId, ct);
        }
    }

    /// <summary>
    /// Locks only the order, for work that has no use for its invoice, or has locked that already. Never lock the invoice
    /// after this.
    /// </summary>
    public static async Task AcquireOrderAsync(MerchelloDbContext db, Guid orderId, CancellationToken ct)
    {
        if (IsSqlServer(db))
        {
            await db.Database.ExecuteSqlAsync(
                $"DECLARE @locked int; SELECT @locked = 1 FROM [merchelloOrders] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {orderId}", ct);
        }
    }

    /// <summary>
    /// Locks several invoices with their orders, for work that changes all of them.
    /// </summary>
    public static async Task AcquireAllAsync(MerchelloDbContext db, IReadOnlyCollection<Guid> invoiceIds, CancellationToken ct)
    {
        if (!IsSqlServer(db))
        {
            return;
        }

        foreach (var invoiceId in invoiceIds.Order())
        {
            await AcquireInvoiceAsync(db, invoiceId, ct);
        }

        List<Guid> orderIds = [];
        foreach (var chunk in invoiceIds.Chunk(500).Select(ids => ids.ToList()))
        {
            orderIds.AddRange(await db.Orders.Where(o => chunk.Contains(o.InvoiceId)).Select(o => o.Id).ToListAsync(ct));
        }

        foreach (var orderId in orderIds.Order())
        {
            await AcquireOrderAsync(db, orderId, ct);
        }
    }

    /// <summary>
    /// Locks only the invoice, for state kept on it.
    /// </summary>
    /// <param name="db">The context of the write scope.</param>
    /// <param name="invoiceId">The invoice.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="changesOrderFirst">
    /// True when an order is changed long before the invoice, as a cancellation does. Then all orders of the invoice are
    /// locked as well, and readers wait for this work before they hold any of them.
    /// </param>
    public static async Task AcquireInvoiceAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken ct, bool changesOrderFirst = false)
    {
        if (!IsSqlServer(db))
        {
            return;
        }

        await db.Database.ExecuteSqlAsync(
            $"DECLARE @locked int; SELECT @locked = 1 FROM [merchelloInvoices] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {invoiceId}", ct);
        if (changesOrderFirst)
        {
            await LockExclusivelyAsync(db, invoiceId, ct);
        }
    }

    /// <summary>
    /// One command, so there is next to no time in which a reader can hold one row and wait for another.
    /// </summary>
    private static async Task LockExclusivelyAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken ct)
    {
        // Reads only the index, so it never waits for the order of somebody else
        var orderIds = await db.Orders.Where(o => o.InvoiceId == invoiceId).Select(o => o.Id).ToListAsync(ct);
        var sql = "DECLARE @locked int; SELECT @locked = 1 FROM [merchelloInvoices] WITH (XLOCK, ROWLOCK) WHERE [Id] = {0};" +
                  string.Concat(orderIds.Select((_, i) => $" SELECT @locked = 1 FROM [merchelloOrders] WITH (XLOCK, ROWLOCK) WHERE [Id] = {{{i + 1}}};"));
        await db.Database.ExecuteSqlAsync(
            FormattableStringFactory.Create(sql, [invoiceId, .. orderIds.Order().Cast<object>()]), ct);
    }

    public static bool IsSqlServer(MerchelloDbContext db) =>
        db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true;
}
