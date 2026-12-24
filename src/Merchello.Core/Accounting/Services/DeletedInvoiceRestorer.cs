using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Brings a deleted invoice back when a gateway takes money for it, so that staff can see the payment and refund it.
/// </summary>
internal static class DeletedInvoiceRestorer
{
    internal const string DeletedReason = "The order was deleted";

    /// <summary>
    /// The invoice comes back as a cancelled one. <see cref="LatePaymentHandler.ApplyAsync"/> then does the rest.
    /// Runs inside the transaction that records the payment.
    /// </summary>
    internal static async Task RestoreAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        var invoice = await db.Invoices
            .Include(i => i.Orders)
            .FirstAsync(i => i.Id == invoiceId, cancellationToken);
        invoice.IsDeleted = false;
        invoice.DateDeleted = null;
        invoice.DateUpdated = nowUtc;
        if (invoice.IsCancelled && LatePaymentHandler.WasCancelledByCheckout(invoice))
        {
            // Checkout gave up on it first, which a late payment undoes. A person who deletes an order does mean it.
            invoice.CancellationReason = DeletedReason;
            invoice.CancelledBy = "Staff";
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.CancelledByExpirationJob);
        }

        if (!invoice.IsCancelled)
        {
            invoice.IsCancelled = true;
            invoice.DateCancelled = nowUtc;
            invoice.CancellationReason = DeletedReason;
            invoice.CancelledBy = "Staff";

            // Deleting has given their stock back already
            foreach (var order in (invoice.Orders ?? []).Where(o => o.Status is not (
                         OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed or OrderStatus.Cancelled)))
            {
                OrderHoldState.SetStatus(order, OrderStatus.Cancelled);
                order.CancelledDate = nowUtc;
                order.CancellationReason = DeletedReason;
                order.DateUpdated = nowUtc;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
