using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// What gives a card its money or its use back: a redemption that did not become a payment, and a dispute that was won.
/// </summary>
public partial class GiftCardService
{
    /// <summary>
    /// How the reference of a checkout redemption starts. <see cref="RecoverLostReversalsAsync"/> only looks at these:
    /// staff may already have repaired an older one by hand.
    /// </summary>
    internal const string RedemptionReferencePrefix = "gc-redeem-";

    /// <summary>
    /// Comes before the reference of a redemption to make the reference of its reversal.
    /// </summary>
    internal const string ReversalReferencePrefix = "gc-comp-";

    // A checkout that is still busy finishes well within this time.
    private static readonly TimeSpan RecoverAfter = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RecoverUntil = TimeSpan.FromDays(30);

    private async Task<CrudResult<GiftCard>> ReverseRedemptionAsync(
        RefundToGiftCardParameters parameters,
        CancellationToken cancellationToken)
    {
        CrudResult<GiftCard> result = new();
        await TransientDatabaseRetry.ExecuteAsync(
            async () => result = await CreditAsync(parameters, cancellationToken),
            logger,
            "Putting money back on a gift card",
            cancellationToken);

        if (!result.Success && parameters.InvoiceId is { } invoiceId)
        {
            var card = await FindCardAsync(parameters.GiftCardId, cancellationToken);
            var amount = FormattableString.Invariant($"{parameters.Amount:0.00} {card?.CurrencyCode}").TrimEnd();
            logger.LogWarning(
                "{Amount} could not go back to gift card {GiftCardId} for invoice {InvoiceId}: {Message}",
                amount,
                parameters.GiftCardId,
                invoiceId,
                result.Messages.FirstOrDefault()?.Message);

            // Every other card takes the money, or the hourly job tries again.
            if (card == null || IsEnded(card))
            {
                await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId,
                [
                    $"{amount} could not go back to gift card {MaskCode(card?.Code ?? string.Empty)}, because the card is cancelled, expired or deleted. " +
                    "The customer paid this amount with the card and got nothing for it. Issue a new gift card for it under Gift cards."
                ], onlyOnce: true);
            }
        }

        return result;
    }

    public async Task<int> RecoverLostReversalsAsync(CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        var from = nowUtc - RecoverUntil;
        var to = nowUtc - RecoverAfter;
        List<(GiftCardTransaction Redemption, Guid? PaymentId, decimal Amount)> lost;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            lost = await scope.ExecuteWithContextAsync<List<(GiftCardTransaction, Guid?, decimal)>>(async db =>
            {
                var cards = ApplyStoreFilter(db.GiftCards);
                var redemptions = await db.GiftCardTransactions
                    .AsNoTracking()
                    .Where(t =>
                        t.TransactionType == GiftCardTransactionType.Redemption &&
                        t.TransactionReference != null &&
                        t.TransactionReference.StartsWith(RedemptionReferencePrefix) &&
                        t.DateCreated >= from &&
                        t.DateCreated <= to &&
                        cards.Any(g => g.Id == t.GiftCardId) &&
                        db.Invoices.Any(i => i.Id == t.InvoiceId) &&
                        !db.Payments.Any(p => p.InvoiceId == t.InvoiceId && p.PaymentSuccess && p.IdempotencyKey == t.TransactionReference) &&
                        !db.GiftCardTransactions.Any(r =>
                            r.GiftCardId == t.GiftCardId &&
                            r.TransactionType == GiftCardTransactionType.Refund &&
                            r.TransactionReference == ReversalReferencePrefix + t.TransactionReference))
                    .ToListAsync(cancellationToken);
                if (redemptions.Count == 0)
                {
                    return [];
                }

                var invoiceIds = redemptions.Select(t => t.InvoiceId).Distinct().ToList();
                var payments = await db.Payments
                    .AsNoTracking()
                    .Where(p => invoiceIds.Contains(p.InvoiceId))
                    .ToListAsync(cancellationToken);
                return
                [
                    .. from redemption in redemptions
                       let payment = payments.FirstOrDefault(p => p.TransactionId == $"gc:{redemption.GiftCardId:N}:{redemption.Id:N}")
                       let refunded = payments.Where(p => payment != null && p.ParentPaymentId == payment.Id && p.PaymentSuccess).Sum(p => Math.Abs(p.Amount))
                       let amount = Math.Abs(redemption.Amount) - refunded
                       where payment is not { PaymentSuccess: true } && amount > 0m
                       select (redemption, payment?.Id, amount)
                ];
            });
            scope.Complete();
        }

        var recovered = 0;
        foreach (var (redemption, paymentId, amount) in lost)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await RefundToGiftCardAsync(new RefundToGiftCardParameters
                {
                    GiftCardId = redemption.GiftCardId,
                    Amount = amount,
                    InvoiceId = redemption.InvoiceId,
                    PaymentId = paymentId,
                    Description = "Automatic reversal of a redemption without a payment",
                    TransactionReference = ReversalReferencePrefix + redemption.TransactionReference,
                    PerformedBy = "System",
                    IsReversal = true
                }, CancellationToken.None);
                recovered += result.Success ? 1 : 0;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Putting back gift card redemption {TransactionId} failed. The next run tries again.",
                    redemption.Id);
            }
        }

        return recovered;
    }

    public async Task<CrudResult<GiftCard>> SuspendForDisputeAsync(
        Guid giftCardId,
        Guid paymentId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var wasSuspended = false;
        var card = await UpdateCardAsync(giftCardId, card =>
        {
            wasSuspended = card.Status == GiftCardStatus.Suspended;
            var paymentIds = GiftCardDisputeSuspension.Read(card);
            if (card.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired ||
                paymentIds.Contains(paymentId) ||
                (wasSuspended && paymentIds.Count == 0))
            {
                return null;
            }

            GiftCardDisputeSuspension.Write(card, [.. wasSuspended ? paymentIds : [], paymentId]);
            card.Status = GiftCardStatus.Suspended;
            return giftCardFactory.CreateTransaction(
                card.Id,
                GiftCardTransactionType.Adjustment,
                0m,
                card.CurrentBalance,
                description: $"Suspended: {reason}",
                performedBy: "System");
        }, cancellationToken);

        if (card is { Status: GiftCardStatus.Suspended } && !wasSuspended)
        {
            await notificationPublisher.PublishAsync(new GiftCardSuspendedNotification(card, reason), CancellationToken.None);
        }

        return ToResult(card);
    }

    public async Task<CrudResult<GiftCard>> EndDisputeSuspensionAsync(
        Guid giftCardId,
        Guid paymentId,
        CancellationToken cancellationToken = default) =>
        ToResult(await UpdateCardAsync(giftCardId, card =>
        {
            var paymentIds = GiftCardDisputeSuspension.Read(card);
            if (!paymentIds.Remove(paymentId))
            {
                return null;
            }

            GiftCardDisputeSuspension.Write(card, paymentIds);
            var isActiveAgain = card.Status == GiftCardStatus.Suspended && paymentIds.Count == 0;
            if (isActiveAgain)
            {
                card.Status = card.CurrentBalance > 0m ? GiftCardStatus.Active : GiftCardStatus.Depleted;
            }

            return giftCardFactory.CreateTransaction(
                card.Id,
                isActiveAgain ? GiftCardTransactionType.Activation : GiftCardTransactionType.Adjustment,
                0m,
                card.CurrentBalance,
                description: isActiveAgain ? "Active again: payment dispute ended" : "Payment dispute ended, another dispute is still open",
                performedBy: "System");
        }, cancellationToken));

    public async Task<CrudResult<GiftCard>> SuspendForRefundAsync(
        Guid giftCardId,
        IReadOnlyCollection<Guid> refundIds,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var isSuspendedNow = false;
        var card = await UpdateCardAsync(giftCardId, card =>
        {
            isSuspendedNow = false;
            if (card.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired)
            {
                return null;
            }

            isSuspendedNow = card.Status != GiftCardStatus.Suspended;
            GiftCardDisputeSuspension.Clear(card);
            GiftCardRefundDecision.Write(card.ExtendedData, refundIds);
            card.Status = GiftCardStatus.Suspended;
            return giftCardFactory.CreateTransaction(
                card.Id,
                GiftCardTransactionType.Adjustment,
                0m,
                card.CurrentBalance,
                description: $"Suspended: {reason}",
                performedBy: "System");
        }, cancellationToken);

        if (card != null && isSuspendedNow)
        {
            await notificationPublisher.PublishAsync(new GiftCardSuspendedNotification(card, reason), CancellationToken.None);
        }

        return ToResult(card);
    }

    /// <summary>
    /// Changes one card with its lock held, and again from fresh values when another server changed it first.
    /// </summary>
    /// <param name="giftCardId">The card.</param>
    /// <param name="change">Changes the card and returns the transaction that records it, or null to change nothing.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The card afterwards, or null when it does not exist.</returns>
    private async Task<GiftCard?> UpdateCardAsync(
        Guid giftCardId,
        Func<GiftCard, GiftCardTransaction?> change,
        CancellationToken cancellationToken)
    {
        using var cardLock = await AcquireCardLockAsync(giftCardId, cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var card = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await ApplyStoreFilter(db.GiftCards).FirstOrDefaultAsync(g => g.Id == giftCardId, cancellationToken);
                    if (tracked != null && change(tracked) is { } transaction)
                    {
                        tracked.DateUpdated = DateTime.UtcNow;
                        tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                        db.GiftCardTransactions.Add(transaction);
                        await db.SaveChangesAsync(cancellationToken);
                    }

                    return tracked;
                });
                scope.Complete();
                return card;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 2)
            {
                logger.LogWarning("Concurrency conflict changing gift card {GiftCardId}; retrying attempt {Attempt}", giftCardId, attempt + 1);
            }
        }
    }

    private async Task<GiftCard?> FindCardAsync(Guid giftCardId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var card = await scope.ExecuteWithContextAsync(async db =>
            await db.GiftCards.AsNoTracking().FirstOrDefaultAsync(g => g.Id == giftCardId, cancellationToken));
        scope.Complete();
        return card;
    }

    private static bool IsEnded(GiftCard card) =>
        card.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired || card.ExpirationDate <= DateTime.UtcNow;

    private static CrudResult<GiftCard> ToResult(GiftCard? card)
    {
        var result = new CrudResult<GiftCard> { ResultObject = card };
        if (card == null)
        {
            result.AddErrorMessage("Gift card not found.");
        }

        return result;
    }
}
