using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Finds the invoices of a customer with a payment, capture or refund that the gateway gave no clear answer about. Like an
/// open order, that is unfinished business: whoever settles it may need to know whose it was.
/// </summary>
internal static class UnansweredPayments
{
    /// <returns>The numbers of the invoices.</returns>
    internal static async Task<List<string>> FindAsync(MerchelloDbContext db, Guid customerId, DateTime nowUtc, CancellationToken ct) =>
        (await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Where(i => i.CustomerId == customerId && !i.IsDeleted)
            .ToListAsync(ct))
        .Where(i => Exists(i, nowUtc))
        .Select(i => i.InvoiceNumber)
        .ToList();

    private static bool Exists(Invoice invoice, DateTime nowUtc) =>
        PaymentAttempts.HasUnanswered(invoice, nowUtc - UnpaidInvoiceExpirationService.PendingAsyncPaymentMaxAge) ||
        invoice.Payments?.Any(p => CaptureAttempts.FindOpen(invoice, p) != null) == true ||
        RefundAttempts.GetUnanswered(invoice).Count > 0;
}
