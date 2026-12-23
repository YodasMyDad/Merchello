using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Locks an order for a status change on every node: always the invoice first, then the order, the same as an invoice
/// edit saves them. Taking them the other way round deadlocks on SQL Server.
/// </summary>
/// <remarks>
/// These are update locks. Other writers wait for them, but a query that joins orders to invoices does not. Such a query
/// can still, rarely, deadlock with the save that follows, for example an invoice read during a cancellation. A write
/// scope on SQLite already keeps every other writer out.
/// </remarks>
internal static class OrderRowLock
{
    /// <summary>
    /// Call first in a write scope, before reading the order, so a change made at the same moment is either seen here
    /// or waits for this one.
    /// </summary>
    public static async Task AcquireAsync(MerchelloDbContext db, Guid orderId, CancellationToken ct)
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

        await AcquireInvoiceAsync(db, invoiceId, ct);
        await db.Database.ExecuteSqlAsync(
            $"DECLARE @locked int; SELECT @locked = 1 FROM [merchelloOrders] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {orderId}", ct);
    }

    /// <summary>
    /// Locks only the invoice, for state kept on it.
    /// </summary>
    public static async Task AcquireInvoiceAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken ct)
    {
        if (IsSqlServer(db))
        {
            await db.Database.ExecuteSqlAsync(
                $"DECLARE @locked int; SELECT @locked = 1 FROM [merchelloInvoices] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {invoiceId}", ct);
        }
    }

    public static bool IsSqlServer(MerchelloDbContext db) =>
        db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true;
}
