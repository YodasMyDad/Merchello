using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// Keeps staff from changing a draft order that its buyer has just ordered or is paying for. Every change that staff save
/// asks this inside its own write, so an order that is placed in the same moment is never cancelled.
/// </summary>
internal static class DraftOrderCheckoutGuard
{
    /// <summary>
    /// Why the draft order cannot be changed because of its checkout invoice, or null.
    /// </summary>
    /// <param name="invoice">The invoice with its orders and payments, or null when nobody went to pay yet.</param>
    /// <param name="state">What was paid. See <see cref="DraftOrderService.GetConvertedInvoicePaymentState"/>.</param>
    /// <param name="cancelsInvoice">
    /// Whether the change cancels the invoice. Then a payment that nobody could confirm stops it too, however old it is and
    /// also when the buyer chose to pay another way: its money can still come, and staff can look it up.
    /// </param>
    /// <param name="nowUtc">The current time.</param>
    public static string? GetProblem(Invoice? invoice, DraftOrderCheckoutPaymentState state, bool cancelsInvoice, DateTime nowUtc)
    {
        if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
        {
            return null;
        }

        if (state == DraftOrderCheckoutPaymentState.Paid || IsOrdered(invoice))
        {
            return DescribeOrdered(invoice);
        }

        if (state == DraftOrderCheckoutPaymentState.PaymentInProgress || IsAtTheBank(invoice, nowUtc))
        {
            return $"The customer is paying for this draft order (invoice {invoice.InvoiceNumber}), so it can't be changed right now. Try again once the payment is confirmed or has failed.";
        }

        return cancelsInvoice && PaymentAttempts.HasUnclear(invoice)
            ? $"A payment for this draft order (invoice {invoice.InvoiceNumber}) was never confirmed, so the customer may have been charged. Look it up at the payment provider, then record it on the invoice, or cancel the invoice if nothing was paid."
            : null;
    }

    /// <summary>Tells staff that the buyer ordered the draft order.</summary>
    public static string DescribeOrdered(Invoice invoice) =>
        $"The customer has already placed this order (invoice {invoice.InvoiceNumber}), so the draft order can no longer be changed. Change or cancel the order instead.";

    /// <summary>
    /// Locks a draft order and its checkout invoice, and reads them. Call it first in the write. The invoice always comes
    /// first, as when checkout makes the order: the other way round deadlocks on SQL Server.
    /// </summary>
    /// <param name="db">The database context.</param>
    /// <param name="drafts">The draft orders staff can change, with everything the caller needs.</param>
    /// <param name="read">The draft order as it was read before.</param>
    /// <param name="getState">Works out what was paid.</param>
    /// <param name="cancelsInvoice">See <see cref="GetProblem"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The draft order, or null when it is gone, its open invoice, and why it cannot be changed, or null.</returns>
    public static async Task<(DraftOrder? Draft, Invoice? Invoice, string? Problem)> LockAsync(
        MerchelloDbContext db,
        IQueryable<DraftOrder> drafts,
        DraftOrder read,
        Func<Invoice?, DraftOrderCheckoutPaymentState> getState,
        bool cancelsInvoice,
        CancellationToken ct)
    {
        if (read.ConvertedInvoiceId is { } readInvoiceId)
        {
            await OrderRowLock.AcquireInvoiceAsync(db, readInvoiceId, ct);
        }

        await SqlServerRowLock.AcquireAsync<DraftOrder>(db, read.Id, ct);
        var draft = await drafts.FirstOrDefaultAsync(d => d.Id == read.Id, ct);
        if (draft?.ConvertedInvoiceId is not { } invoiceId)
        {
            return (draft, null, null);
        }

        var invoice = await db.Invoices
            .Include(i => i.Payments)
            .Include(i => i.Orders!)
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted && !i.IsCancelled, ct);
        var problem = GetProblem(invoice, getState(invoice), cancelsInvoice, DateTime.UtcNow);
        if (problem == null && invoice != null && read.ConvertedInvoiceId != invoiceId)
        {
            problem = "The customer has just gone to pay for this draft order. Reload it and try again.";
        }

        return (draft, invoice, problem);
    }

    private static bool IsOrdered(Invoice invoice) =>
        !string.IsNullOrWhiteSpace(invoice.PurchaseOrder) ||
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished) ||
        invoice.Payments?.Any(p => p is { PaymentSuccess: true, PaymentType: PaymentType.Payment, Amount: 0m }) == true ||
        invoice.Orders?.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed) == true;

    /// <summary>
    /// Whether the buyer is confirming the payment with their bank in the browser. Nothing tells the shop when they give up.
    /// </summary>
    private static bool IsAtTheBank(Invoice invoice, DateTime nowUtc) =>
        PaymentAttempts.GetOpenInBrowser([invoice], key: string.Empty)
            .Any(attempt => nowUtc - attempt.SentUtc < LatePaymentHandler.PayAnotherWayDelay);
}
