using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Reads the outbound delivery table without waiting for, or deadlocking with, deliveries that others are storing or
/// sending at the same moment. On SQL Server a plain query scans the table while it is small, and a scan locks every row.
/// Rows found by primary key need nothing special.
/// </summary>
internal static class OutboundDeliveryRows
{
    /// <summary>
    /// The deliveries of one invoice. Always uses the index on entity type and ID, so no row of another order is locked.
    /// </summary>
    public static IQueryable<OutboundDelivery> ForInvoice(MerchelloDbContext db, Guid invoiceId) =>
        (OrderRowLock.IsSqlServer(db)
            ? db.OutboundDeliveries.FromSql(
                $"""
                SELECT * FROM [merchelloOutboundDeliveries]
                WITH (FORCESEEK([IX_merchelloOutboundDeliveries_EntityType_EntityId]([EntityType], [EntityId])))
                WHERE [EntityType] = N'Invoice' AND [EntityId] = {invoiceId}
                """)
            : db.OutboundDeliveries.Where(d => d.EntityType == "Invoice" && d.EntityId == invoiceId))
        .AsNoTracking();

    /// <summary>
    /// Every delivery that nobody is writing at this moment, for a job that looks for work. It finds the others in its next
    /// run. Only for reading: check the state of a row again when you update it.
    /// </summary>
    public static IQueryable<OutboundDelivery> NotBeingWritten(MerchelloDbContext db) =>
        (OrderRowLock.IsSqlServer(db)
            ? db.OutboundDeliveries.FromSql($"SELECT * FROM [merchelloOutboundDeliveries] WITH (READPAST, READCOMMITTEDLOCK)")
            : db.OutboundDeliveries)
        .AsNoTracking();
}
