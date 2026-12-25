using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reviews.Services;

/// <summary>
/// Looks at the order as it is now, just before a review e-mail goes out. The invitation was planned days earlier.
/// </summary>
internal static class ReviewInvitationSendCheck
{
    public static async Task<ReviewInvitationSendCheckResult> CheckAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IPaymentService? paymentService,
        ReviewInvitation invitation,
        bool requireMarketingConsent,
        CancellationToken ct)
    {
        ReviewInvitationSendCheckResult result;
        using (var scope = scopeProvider.CreateScope())
        {
            result = await scope.ExecuteWithContextAsync(db => CheckRecordsAsync(db, invitation, requireMarketingConsent, ct));
            scope.Complete();
        }

        if (result.Decision != ReviewInvitationSendDecision.Send || paymentService == null)
        {
            return result;
        }

        return await paymentService.GetInvoicePaymentStatusAsync(invitation.InvoiceId, ct) switch
        {
            InvoicePaymentStatus.Refunded => Stop("The order was refunded in full."),
            InvoicePaymentStatus.ChargedBack => Stop("The payment was charged back."),
            _ => result
        };
    }

    private static async Task<ReviewInvitationSendCheckResult> CheckRecordsAsync(
        MerchelloDbContext db,
        ReviewInvitation invitation,
        bool requireMarketingConsent,
        CancellationToken ct)
    {
        var invoice = await db.Invoices
            .AsNoTracking()
            .Where(i => i.Id == invitation.InvoiceId)
            .Select(i => new { i.IsDeleted, i.IsCancelled })
            .FirstOrDefaultAsync(ct);
        if (invoice == null || invoice.IsDeleted)
        {
            return Stop("The order was deleted.");
        }

        if (invoice.IsCancelled)
        {
            return Stop("The order was cancelled.");
        }

        var customer = invitation.CustomerId is { } customerId
            ? await db.Customers
                .AsNoTracking()
                .Where(c => c.Id == customerId)
                .Select(c => new { c.IsAnonymized, c.AcceptsMarketing })
                .FirstOrDefaultAsync(ct)
            : null;
        if (customer is { IsAnonymized: true })
        {
            return Stop("The customer's data was erased.");
        }

        if (requireMarketingConsent && customer is not { AcceptsMarketing: true })
        {
            return Stop("The customer does not accept marketing.");
        }

        var orders = await db.Orders
            .AsNoTracking()
            .Where(o => o.InvoiceId == invitation.InvoiceId)
            .Select(o => new { o.Id, o.Status })
            .ToListAsync(ct);
        if (orders.Count > 0 && orders.All(o => o.Status == OrderStatus.Cancelled))
        {
            return Stop("The order was cancelled.");
        }

        if (await IsEverythingReturnedAsync(
                db,
                invitation.InvoiceId,
                [.. orders.Where(o => o.Status != OrderStatus.Cancelled).Select(o => o.Id)],
                ct))
        {
            return Stop("Everything in the order was returned.");
        }

        return orders.Any(o => o.Status == OrderStatus.OnHold)
            ? new ReviewInvitationSendCheckResult(ReviewInvitationSendDecision.Postpone, "The order is on hold.")
            : new ReviewInvitationSendCheckResult(ReviewInvitationSendDecision.Send);
    }

    private static async Task<bool> IsEverythingReturnedAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        List<Guid> orderIds,
        CancellationToken ct)
    {
        // With an exchange the customer still has a product from this shop to review
        var returned = await db.ReturnLineItems
            .AsNoTracking()
            .Where(li => li.Return!.InvoiceId == invoiceId &&
                         li.Return.ReturnType != ReturnType.Exchange &&
                         li.Return.Status != ReturnStatus.Rejected &&
                         li.Return.Status != ReturnStatus.Cancelled &&
                         li.QuantityReceived > 0)
            .Select(li => new { li.OriginalLineItemId, li.QuantityReceived })
            .ToListAsync(ct);
        if (returned.Count == 0)
        {
            return false;
        }

        var bought = await db.LineItems
            .AsNoTracking()
            .Where(li => li.OrderId != null &&
                         orderIds.Contains(li.OrderId.Value) &&
                         li.LineItemType == LineItemType.Product &&
                         li.ProductId != null)
            .Select(li => new { li.Id, li.Quantity })
            .ToListAsync(ct);
        var returnedByLine = returned.ToLookup(li => li.OriginalLineItemId, li => li.QuantityReceived);

        return bought.Count > 0 && bought.All(li => returnedByLine[li.Id].Sum() >= li.Quantity);
    }

    private static ReviewInvitationSendCheckResult Stop(string reason) =>
        new(ReviewInvitationSendDecision.Stop, reason);
}
