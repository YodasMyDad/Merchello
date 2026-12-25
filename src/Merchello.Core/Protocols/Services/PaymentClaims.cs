using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Protocols.Services;

/// <summary>
/// Whoever starts to pay a session keeps it for themselves until the outcome is known, so that nobody pays twice. This finds
/// out when nothing was charged after all: the payment failed, or the process stopped before it asked the gateway.
/// </summary>
internal static class PaymentClaims
{
    /// <summary>
    /// Whether the session can be paid again. Time alone never decides that: the payment attempts on the invoices must show
    /// that nothing was or can still be charged. A claim without an invoice must also be old, because its owner may only be
    /// about to pay. A buyer who has an invoice keeps the session: their browser can still pay it.
    /// </summary>
    public static async Task<bool> CanReleaseAsync(IInvoiceService invoiceService, ProtocolSession session, CancellationToken ct)
    {
        var isOld = DateTimeOffset.UtcNow - session.UpdatedAtUtc >= LatePaymentHandler.PayAnotherWayDelay;
        var mayHaveEnded = session.Status switch
        {
            ProtocolSessionStatuses.CompleteInProgress => session.InvoiceId != null || isOld,
            ProtocolSessionStatuses.BuyerIsPaying => session.InvoiceId == null && isOld,
            _ => false
        };

        // An invoice that was made during the claim of the buyer may be open in their browser, even if it is not stored here.
        DateTime? noInvoiceSince = session.Status == ProtocolSessionStatuses.BuyerIsPaying ? session.UpdatedAtUtc.UtcDateTime : null;
        return mayHaveEnded &&
               invoiceService is ICheckoutInvoiceService checkoutInvoiceService &&
               await checkoutInvoiceService.HasNoPaymentAsync(session.Id, noInvoiceSince, ct) &&
               await invoiceService.GetPaidInvoiceForBasketAsync(session.Id, ct) == null;
    }

    /// <summary>
    /// Lets the session be paid again when it can be.
    /// </summary>
    /// <returns>True for the one caller that released it.</returns>
    public static async Task<bool> TryReleaseAsync(
        IProtocolSessionStore sessionStore,
        IInvoiceService invoiceService,
        ProtocolSession session,
        CancellationToken ct) =>
        await CanReleaseAsync(invoiceService, session, ct) && await sessionStore.TryReleaseClaimAsync(session, ct);

    /// <summary>
    /// Whether nobody pays the session or has paid it. When so, nobody can claim it either until the transaction of
    /// <paramref name="db"/> ends, because the row stays locked.
    /// </summary>
    public static async Task<bool> HoldOffClaimsAsync(MerchelloDbContext db, Guid sessionId, CancellationToken ct) =>
        await db.ProtocolSessions
            .Where(x => x.Id == sessionId &&
                        x.Status != ProtocolSessionStatuses.CompleteInProgress &&
                        x.Status != ProtocolSessionStatuses.BuyerIsPaying &&
                        x.Status != ProtocolSessionStatuses.Completed &&
                        x.Status != ProtocolSessionStatuses.Canceled)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConcurrencyStamp, x => x.ConcurrencyStamp), ct) == 1;

    /// <summary>
    /// Claims a session for the buyer, who starts to pay in their browser.
    /// </summary>
    /// <returns>The claim. Refused when the agent is paying; neither when the basket has no session.</returns>
    public static async Task<(BuyerCheckoutClaim? Claim, bool IsRefused)> ClaimForBuyerAsync(
        IProtocolSessionStore sessionStore,
        IInvoiceService invoiceService,
        Guid sessionId,
        CancellationToken ct)
    {
        var claim = await sessionStore.TryClaimForBuyerAsync(sessionId, ct);
        var session = claim == null ? await sessionStore.GetByIdAsync(sessionId, ct) : null;
        if (session != null && await TryReleaseAsync(sessionStore, invoiceService, session, ct))
        {
            claim = await sessionStore.TryClaimForBuyerAsync(sessionId, ct);
        }

        return (claim, claim == null && session != null);
    }
}
