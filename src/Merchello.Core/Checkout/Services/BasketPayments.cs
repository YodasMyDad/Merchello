using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Tells whether a basket is being paid or was paid. When its payment settles the basket is deleted, with everything in it.
/// </summary>
internal static class BasketPayments
{
    /// <summary>
    /// Whether one of the baskets has an order that can still be paid, or money is on its way for it.
    /// </summary>
    public static async Task<bool> IsAnyBeingPaidAsync(MerchelloDbContext db, IEnumerable<Guid> basketIds, CancellationToken ct)
    {
        foreach (var basketId in basketIds)
        {
            var invoiceIds = await LatePaymentHandler.GetInvoiceIdsAsync(db, basketId, null, ct);
            var invoices = await LatePaymentHandler.LoadHoldCandidatesAsync(db, basketId, invoiceIds, ct);
            if (invoices.Any(i => !i.IsCancelled) || LatePaymentHandler.GetPaymentHold(invoices, DateTime.UtcNow) != null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a payment for the basket is on its way right now, so its contents must stay what the shopper paid for.
    /// </summary>
    public static async Task<bool> HasPaymentInFlightAsync(MerchelloDbContext db, Guid basketId, CancellationToken ct)
    {
        var invoiceIds = await LatePaymentHandler.GetInvoiceIdsAsync(db, basketId, null, ct);
        var invoices = await LatePaymentHandler.LoadHoldCandidatesAsync(db, basketId, invoiceIds, ct);
        return LatePaymentHandler.GetPaymentHold(invoices, DateTime.UtcNow) != null;
    }

    /// <summary>
    /// The baskets that became a confirmed order.
    /// </summary>
    public static async Task<HashSet<Guid>> GetOrderedAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> basketIds,
        CancellationToken ct)
    {
        var invoices = await db.Invoices
            .AsNoTracking()
            .Where(i => i.BasketId != null && basketIds.Contains(i.BasketId.Value) && !i.IsDeleted && !i.IsCancelled)
            .Select(i => new { BasketId = i.BasketId!.Value, i.PurchaseOrder, i.ExtendedData })
            .ToListAsync(ct);
        return invoices
            .Where(i => !string.IsNullOrWhiteSpace(i.PurchaseOrder) ||
                        i.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished))
            .Select(i => i.BasketId)
            .ToHashSet();
    }
}
