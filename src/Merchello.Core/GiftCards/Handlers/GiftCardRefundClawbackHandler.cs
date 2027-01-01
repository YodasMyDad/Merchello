using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.GiftCards.Handlers;

/// <summary>
/// Takes back bought gift cards when the money for them went back, and tells staff. <see cref="PurchasedGiftCardReview"/>
/// has the rule. While a payment is disputed its cards are suspended. When the dispute ends, the cards that the store
/// has the money for can be used again, and the cards that waited for the dispute are issued.
/// </summary>
[NotificationHandlerPriority(1560)]
[method: ActivatorUtilitiesConstructor]
public class GiftCardRefundClawbackHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    IGiftCardService giftCardService,
    ILogger<GiftCardRefundClawbackHandler> logger,
    IStoreContext? storeContext,
    IMerchelloMultiStoreService? multiStoreService,
    ICurrencyService currencyService,
    IAuditTrailService? auditTrailService,
    IPurchasedGiftCardService? purchasedGiftCardService)
    : INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<PaymentRefundFailedNotification>,
      INotificationAsyncHandler<PaymentVoidedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<PaymentDisputeOpenedNotification>,
      INotificationAsyncHandler<PaymentDisputeResolvedNotification>
{
    // Of the run that is going on. Notifications come one after another.
    private bool _hasUnsavedCard;

    /// <summary>
    /// Without the last services, a dispute that ends leaves no audit entry and issues no waiting card.
    /// </summary>
    public GiftCardRefundClawbackHandler(
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        IPaymentService paymentService,
        IGiftCardService giftCardService,
        ILogger<GiftCardRefundClawbackHandler> logger,
        IStoreContext? storeContext = null,
        IMerchelloMultiStoreService? multiStoreService = null)
        : this(
            efCoreScopeProvider,
            paymentService,
            giftCardService,
            logger,
            storeContext,
            multiStoreService,
            new CurrencyService(Options.Create(new MerchelloSettings())),
            null,
            null)
    {
    }

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken) =>
        HandleRefundAsync(notification.OriginalPayment.InvoiceId, notification.RefundPayment.Id, cancellationToken);

    public Task HandleAsync(PaymentRefundFailedNotification notification, CancellationToken cancellationToken) =>
        HandleFailedRefundAsync(notification.RefundPayment, isRepeat: false, cancellationToken);

    public async Task HandleAsync(PaymentVoidedNotification notification, CancellationToken cancellationToken)
    {
        // An authorization that ends has issued no cards.
        if (notification.WasCaptured)
        {
            await HandleDeniedPaymentAsync(notification.Payment.InvoiceId, notification.Payment.Id, cancellationToken);
        }
    }

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken) =>
        HandleCancelledInvoiceAsync(notification.Invoice.Id, cancellationToken);

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.NewStatus == OrderStatus.Cancelled && notification.OldStatus != OrderStatus.Cancelled)
        {
            await HandleCancelledOrderAsync(notification.Order.InvoiceId, notification.Order.Id, cancellationToken);
        }
    }

    public Task HandleAsync(PaymentDisputeOpenedNotification notification, CancellationToken cancellationToken) =>
        HandleOpenedDisputeAsync(notification.Payment, isRepeat: false, cancellationToken);

    public Task HandleAsync(PaymentDisputeResolvedNotification notification, CancellationToken cancellationToken) =>
        HandleEndedDisputeAsync(
            notification.Payment, notification.Outcome, notification.ReversedChargeback != null, isRepeat: false, cancellationToken);

    /// <summary>
    /// Does what was left undone, see <see cref="GiftCardFollowUp"/>. Everything is worked out from the invoice as it is now.
    /// </summary>
    /// <returns>False when it failed again.</returns>
    internal async Task<bool> RepeatAsync(Guid invoiceId, string entry, CancellationToken cancellationToken)
    {
        var (change, id) = GiftCardFollowUp.Read(entry);
        Payment? payment;
        bool isReversedChargeback;
        bool isInvoiceCancelled;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (payment, isReversedChargeback, isInvoiceCancelled) = await scope.ExecuteWithContextAsync(async db => (
                await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.InvoiceId == invoiceId, cancellationToken),
                await db.Payments.AnyAsync(
                    p => p.ParentPaymentId == id && p.PaymentType == PaymentType.Chargeback && !p.PaymentSuccess, cancellationToken),
                await db.Invoices.AnyAsync(i => i.Id == invoiceId && i.IsCancelled, cancellationToken)));
            scope.Complete();
        }

        return (change, payment) switch
        {
            (GiftCardFollowUp.Refunded, { PaymentSuccess: true }) => await HandleRefundAsync(invoiceId, id, cancellationToken),
            (GiftCardFollowUp.RefundFailed, { PaymentSuccess: false }) =>
                await HandleFailedRefundAsync(payment, isRepeat: true, cancellationToken),
            (GiftCardFollowUp.PaymentDenied, { PaymentSuccess: false }) =>
                await HandleDeniedPaymentAsync(invoiceId, id, cancellationToken),
            (GiftCardFollowUp.DisputeOpened, { IsDisputed: true }) =>
                await HandleOpenedDisputeAsync(payment, isRepeat: true, cancellationToken),
            (GiftCardFollowUp.DisputeEnded, { IsDisputed: false }) => await HandleEndedDisputeAsync(
                payment, payment.DisputeStatus, isReversedChargeback, isRepeat: true, cancellationToken),
            (GiftCardFollowUp.OrderCancelled, _) => await HandleCancelledOrderAsync(invoiceId, id, cancellationToken),
            (GiftCardFollowUp.InvoiceCancelled, _) when isInvoiceCancelled =>
                await HandleCancelledInvoiceAsync(invoiceId, cancellationToken),
            // It was undone since then, and that has its own entry
            _ => true
        };
    }

    private Task<bool> HandleRefundAsync(Guid invoiceId, Guid refundId, CancellationToken cancellationToken) =>
        RunAsync(invoiceId, GiftCardFollowUp.Refunded, refundId, () =>
            ReviewAsync(invoiceId, PurchasedGiftCardReviewTrigger.Refund, null, cancellationToken), cancellationToken);

    private Task<bool> HandleFailedRefundAsync(Payment refund, bool isRepeat, CancellationToken cancellationToken) =>
        RunAsync(refund.InvoiceId, GiftCardFollowUp.RefundFailed, refund.Id, async () =>
        {
            await TellAboutFailedRefundAsync(refund, isRepeat, cancellationToken);
            await IssueWaitingCardsAsync(refund.InvoiceId, cancellationToken);
        }, cancellationToken);

    private Task<bool> HandleDeniedPaymentAsync(Guid invoiceId, Guid paymentId, CancellationToken cancellationToken) =>
        RunAsync(invoiceId, GiftCardFollowUp.PaymentDenied, paymentId, () =>
            ReviewAsync(invoiceId, PurchasedGiftCardReviewTrigger.PaymentDenied, null, cancellationToken), cancellationToken);

    private Task<bool> HandleCancelledInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken) =>
        RunAsync(invoiceId, GiftCardFollowUp.InvoiceCancelled, invoiceId, () =>
            ReviewAsync(invoiceId, PurchasedGiftCardReviewTrigger.InvoiceCancelled, null, cancellationToken), cancellationToken);

    // A cancelled order can say what an earlier refund was for.
    private Task<bool> HandleCancelledOrderAsync(Guid invoiceId, Guid orderId, CancellationToken cancellationToken) =>
        RunAsync(invoiceId, GiftCardFollowUp.OrderCancelled, orderId, async () =>
        {
            await ReviewAsync(invoiceId, PurchasedGiftCardReviewTrigger.OrderCancelled, null, cancellationToken);
            await IssueWaitingCardsAsync(invoiceId, cancellationToken);
        }, cancellationToken);

    private Task<bool> HandleOpenedDisputeAsync(Payment payment, bool isRepeat, CancellationToken cancellationToken) =>
        RunAsync(payment.InvoiceId, GiftCardFollowUp.DisputeOpened, payment.Id, () =>
            SuspendForDisputeAsync(payment, isRepeat, cancellationToken), cancellationToken);

    private Task<bool> HandleEndedDisputeAsync(
        Payment payment,
        string? outcome,
        bool isReversedChargeback,
        bool isRepeat,
        CancellationToken cancellationToken)
    {
        var invoiceId = payment.InvoiceId;
        PurchasedGiftCardReviewTrigger? trigger = outcome?.Trim().ToLowerInvariant() switch
        {
            "won" => PurchasedGiftCardReviewTrigger.DisputeWon,
            "lost" => PurchasedGiftCardReviewTrigger.DisputeLost,
            _ => null
        };
        return RunAsync(invoiceId, GiftCardFollowUp.DisputeEnded, payment.Id, async () =>
        {
            // Nobody knows whether the store has the money.
            if (trigger == null)
            {
                await TellAboutUnknownOutcomeAsync(invoiceId, isRepeat, cancellationToken);
                return;
            }

            await ReviewAsync(invoiceId, trigger.Value, payment.Id, cancellationToken);
            if (trigger == PurchasedGiftCardReviewTrigger.DisputeLost)
            {
                await WarnAboutReturnStoreCreditAsync(invoiceId, cancellationToken);
            }
            else if (isReversedChargeback)
            {
                await TellAboutCancelledCardsAsync(invoiceId, isRepeat, cancellationToken);
            }

            await IssueWaitingCardsAsync(invoiceId, cancellationToken);
        }, cancellationToken);
    }

    /// <returns>False when the work, or a part of it, failed. Its entry on the invoice then stays, and it is repeated later.</returns>
    private async Task<bool> RunAsync(Guid invoiceId, string change, Guid id, Func<Task> work, CancellationToken cancellationToken)
    {
        if (invoiceId == Guid.Empty)
        {
            return true;
        }

        _hasUnsavedCard = false;
        try
        {
            await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
            {
                bool hasGiftCards;
                Guid? storeId;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (hasGiftCards, storeId) = await scope.ExecuteWithContextAsync(async db => (
                        await db.GiftCards.AnyAsync(g => g.SourceInvoiceId == invoiceId, cancellationToken) ||
                        await db.Orders.AnyAsync(
                            o => o.InvoiceId == invoiceId && o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard),
                            cancellationToken) ||
                        await db.Returns.AnyAsync(
                            r => r.InvoiceId == invoiceId &&
                                 r.Status == ReturnStatus.Completed &&
                                 r.GiftCardId != null &&
                                 r.RefundPaymentId == null,
                            cancellationToken),
                        await db.Invoices.Where(i => i.Id == invoiceId).Select(i => i.StoreId).FirstOrDefaultAsync(cancellationToken)));
                    scope.Complete();
                }

                if (!hasGiftCards)
                {
                    return;
                }

                await WaitForCardsBeingIssuedAsync(invoiceId, cancellationToken);

                // The cards of one invoice belong to its store.
                var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(storeId, multiStoreService, cancellationToken);
                using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
                await work();
                if (!_hasUnsavedCard)
                {
                    await UnfinishedWorkStore.FinishEntryAsync(
                        efCoreScopeProvider, invoiceId, UnfinishedWork.GiftCardsKey, GiftCardFollowUp.Entry(change, id), logger);
                }
            }, cancellationToken);
            return !_hasUnsavedCard;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error reviewing the gift cards of invoice {InvoiceId} after {Change}", invoiceId, change);
            return false;
        }
    }

    private Task IssueWaitingCardsAsync(Guid invoiceId, CancellationToken cancellationToken) =>
        purchasedGiftCardService?.IssueAsync(invoiceId, cancellationToken) ?? Task.CompletedTask;

    /// <summary>
    /// A card can be on its way at the same moment as the refund, on another server. Its transaction holds the invoice,
    /// so after this wait the card is either visible, or its transaction sees the refund and issues nothing.
    /// </summary>
    private Task WaitForCardsBeingIssuedAsync(Guid invoiceId, CancellationToken cancellationToken) =>
        TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await DeadlockPriority.YieldToOthersAsync(db, cancellationToken);
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken);
                return true;
            });
            scope.Complete();
        }, logger, "Waiting for gift cards that are being issued", cancellationToken);

    private async Task ReviewAsync(
        Guid invoiceId,
        PurchasedGiftCardReviewTrigger trigger,
        Guid? endedDisputePaymentId,
        CancellationToken cancellationToken)
    {
        PurchasedGiftCardReviewResult? review;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            review = await scope.ExecuteWithContextAsync(async db =>
                await PurchasedGiftCardReview.DecideAsync(
                    db, invoiceId, trigger, endedDisputePaymentId, paymentService, currencyService, cancellationToken));
            scope.Complete();
        }

        if (review == null)
        {
            return;
        }

        // A card can go through the same change again, for example when a refund failed and was made again.
        List<string> changes = [];
        List<string> reminders = [];
        foreach (var (card, verdict) in review.Cards)
        {
            var note = verdict switch
            {
                PurchasedGiftCardVerdict.Refunded => await TakeBackAsync(card, trigger, review, cancellationToken),
                PurchasedGiftCardVerdict.Unclear when trigger == PurchasedGiftCardReviewTrigger.PaymentDenied =>
                    await SuspendForDeniedPaymentAsync(card, review, cancellationToken),
                PurchasedGiftCardVerdict.Unclear => await AskStaffAsync(card, review, cancellationToken),
                PurchasedGiftCardVerdict.Release => await ReleaseAsync(card, trigger, endedDisputePaymentId, cancellationToken),
                _ => await KeepAsync(card, trigger, endedDisputePaymentId, review, cancellationToken)
            };
            if (note != null)
            {
                (verdict == PurchasedGiftCardVerdict.Keep ? reminders : changes).Add(note);
            }
        }

        await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId, changes, onlyOnce: false);
        await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId, reminders, onlyOnce: true);
    }

    private async Task<string?> TakeBackAsync(
        GiftCard card,
        PurchasedGiftCardReviewTrigger trigger,
        PurchasedGiftCardReviewResult review,
        CancellationToken cancellationToken)
    {
        var reason = trigger == PurchasedGiftCardReviewTrigger.InvoiceCancelled
            ? "Purchasing invoice was cancelled"
            : review.ReturnedAs == "chargeback"
                ? "Chargeback lost on purchasing invoice"
                : review.CancelledOrderCards.Contains(card.Id) ? "Its order was cancelled and refunded" : "Purchasing invoice was refunded";
        if (IsSpent(card))
        {
            return WasSaved(await giftCardService.SuspendForRefundAsync(
                    card.Id, review.RefundIds, $"{reason} (partially spent; merchant review required)", cancellationToken), card)
                ? DescribeSpent(card, reason)
                : null;
        }

        return WasSaved(await giftCardService.CancelGiftCardAsync(card.Id, reason, "System", cancellationToken), card)
            ? $"Purchased {Describe(card)} was cancelled ({reason})."
            : null;
    }

    private async Task<string?> AskStaffAsync(GiftCard card, PurchasedGiftCardReviewResult review, CancellationToken cancellationToken)
    {
        var what = FormattableString.Invariant($"{review.ReturnedAs} of {review.UnexplainedAmount:0.00} {review.Invoice.CurrencyCode}");
        var reason = $"It is not clear whether the {what} on the purchasing invoice was for this card";
        if (!WasSaved(await giftCardService.SuspendForRefundAsync(card.Id, review.RefundIds, reason, cancellationToken), card))
        {
            return null;
        }

        var decide = $"It is not clear what the {what} was for: {Describe(card)}, or something else. If the customer may use the card, activate it under Gift cards. If the {review.ReturnedAs} was for the card, there is nothing to do: it stays suspended.";
        return IsSpent(card)
            ? $"{DescribeSpent(card, "Partial refund of the purchasing invoice")} {decide}"
            : decide;
    }

    private async Task<string?> SuspendForDeniedPaymentAsync(
        GiftCard card,
        PurchasedGiftCardReviewResult review,
        CancellationToken cancellationToken)
    {
        const string reason = "The payment for the card was denied after it had been confirmed";
        if (!WasSaved(await giftCardService.SuspendForRefundAsync(card.Id, review.RefundIds, reason, cancellationToken), card))
        {
            return null;
        }

        return IsSpent(card)
            ? DescribeSpent(card, reason)
            : $"{reason}, so {Describe(card)} was suspended. If the money still comes in, activate the card under Gift cards.";
    }

    /// <summary>
    /// Staff refund the customer again, so the cards stay as they are. Only when staff leave it at that, the customer needs them.
    /// </summary>
    private async Task TellAboutFailedRefundAsync(Payment refund, bool isRepeat, CancellationToken cancellationToken)
    {
        var amount = FormattableString.Invariant($"{Math.Abs(refund.Amount):0.00} {refund.CurrencyCode}");
        var notes = (await giftCardService.GetGiftCardsBySourceInvoiceAsync(refund.InvoiceId, cancellationToken))
            .Where(card => card.CardType != GiftCardType.StoreCredit)
            .Select(card => card.Status switch
            {
                GiftCardStatus.Suspended when GiftCardRefundDecision.Covers(card, [refund.Id]) =>
                    $"The refund of {amount} failed, and {Describe(card)} is suspended because of it. If you do not refund the customer again, activate the card under Gift cards.",
                GiftCardStatus.Cancelled =>
                    $"The refund of {amount} failed, and {Describe(card)} is cancelled. If you do not refund the customer again, and the card was cancelled because of this refund, issue a new card under Gift cards.",
                _ => null
            })
            .OfType<string>()
            .ToList();
        await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, refund.InvoiceId, notes, onlyOnce: isRepeat);
    }

    /// <summary>
    /// A cancelled card is gone for good, and the customer may have been given something else for it, so staff decide.
    /// </summary>
    private async Task TellAboutCancelledCardsAsync(Guid invoiceId, bool isRepeat, CancellationToken cancellationToken)
    {
        var notes = (await giftCardService.GetGiftCardsBySourceInvoiceAsync(invoiceId, cancellationToken))
            .Where(card => card.CardType != GiftCardType.StoreCredit && card.Status == GiftCardStatus.Cancelled)
            .Select(card => $"The payment dispute was won after it had been lost, and {Describe(card)} is cancelled. If the card was cancelled because of the lost dispute and the customer should have it, issue a new card under Gift cards.")
            .ToList();
        await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId, notes, onlyOnce: isRepeat);
    }

    private async Task<string?> ReleaseAsync(
        GiftCard card,
        PurchasedGiftCardReviewTrigger trigger,
        Guid? endedDisputePaymentId,
        CancellationToken cancellationToken)
    {
        var ended = trigger == PurchasedGiftCardReviewTrigger.DisputeWon
            ? "the payment dispute was won"
            : "the payment dispute has ended, and the money for the card was not lost";
        var saved = await giftCardService.EndDisputeSuspensionAsync(card.Id, endedDisputePaymentId ?? Guid.Empty, cancellationToken);
        if (!WasSaved(saved, card))
        {
            return null;
        }

        if (saved.ResultObject?.Status is not (GiftCardStatus.Active or GiftCardStatus.Depleted))
        {
            return DescribeStillSuspended(card, trigger);
        }

        if (auditTrailService != null)
        {
            await auditTrailService.LogAsync(new LogAuditEntryParameters
            {
                StoreId = card.StoreId,
                EntityType = "GiftCard",
                EntityId = card.Id,
                EntityReference = GiftCardCodeMask.Mask(card.Code),
                Action = AuditAction.Activated,
                ActionDescription = $"Gift card {GiftCardCodeMask.Mask(card.Code)} is active again, because {ended}.",
                UserName = "System",
                Source = "System"
            }, cancellationToken);
        }

        return $"{char.ToUpperInvariant(ended[0])}{ended[1..]}, so {Describe(card)} is active again.";
    }

    private async Task<string?> KeepAsync(
        GiftCard card,
        PurchasedGiftCardReviewTrigger trigger,
        Guid? endedDisputePaymentId,
        PurchasedGiftCardReviewResult review,
        CancellationToken cancellationToken)
    {
        // Another dispute still keeps this card suspended.
        if (endedDisputePaymentId is { } paymentId && GiftCardDisputeSuspension.Read(card).Contains(paymentId))
        {
            WasSaved(await giftCardService.EndDisputeSuspensionAsync(card.Id, paymentId, cancellationToken), card);
        }

        if (card.Status == GiftCardStatus.Suspended)
        {
            return trigger == PurchasedGiftCardReviewTrigger.DisputeWon ? DescribeStillSuspended(card, trigger) : null;
        }

        var isOrderCancelled = review.CancelledOrderCards.Contains(card.Id);
        var refunded = FormattableString.Invariant($"{review.UnexplainedAmount:0.00} {review.Invoice.CurrencyCode}");
        return trigger switch
        {
            PurchasedGiftCardReviewTrigger.OrderCancelled or PurchasedGiftCardReviewTrigger.InvoiceCancelled when isOrderCancelled =>
                $"The order of {Describe(card)} was cancelled, but the customer can still use the card, because its money was not refunded. When you refund it, the card is taken back.",
            PurchasedGiftCardReviewTrigger.Refund when isOrderCancelled && review.UnexplainedAmount > 0m =>
                $"The refund of {refunded} is less than the price of {Describe(card)}, whose order is cancelled, so the customer can still use the card. If the refund was for the card, cancel the card under Gift cards.",
            PurchasedGiftCardReviewTrigger.Refund when review.SamePriceCards.Contains(card.Id) =>
                $"A refund has the price of {Describe(card)}, but the customer can still use the card, because the refund can also have been for something else. If it was for the card, cancel the card under Gift cards.",
            _ => null
        };
    }

    private async Task SuspendForDisputeAsync(Payment payment, bool isRepeat, CancellationToken cancellationToken)
    {
        const string reason = "Payment dispute opened on purchasing invoice";
        List<string> notes = [];
        foreach (var card in await GetOpenCardsAsync(payment.InvoiceId, cancellationToken))
        {
            // Another open dispute of the same payment suspended it, and staff have read about that.
            if (!isRepeat && card.Status == GiftCardStatus.Suspended && GiftCardDisputeSuspension.Read(card).Contains(payment.Id))
            {
                continue;
            }

            // Another dispute that suspended the card gets this one next to it.
            if (card.Status != GiftCardStatus.Suspended || GiftCardDisputeSuspension.IsSuspendedByDispute(card))
            {
                WasSaved(await giftCardService.SuspendForDisputeAsync(
                    card.Id, payment.Id, IsSpent(card) ? $"{reason} (partially spent; merchant review required)" : reason, cancellationToken), card);
            }

            notes.Add(IsSpent(card)
                ? DescribeSpent(card, reason)
                : FormattableString.Invariant(
                    $"Purchased gift card {giftCardService.MaskCode(card.Code)} ({card.CurrentBalance:0.00} {card.CurrencyCode}) was suspended pending payment dispute resolution."));
        }

        await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, payment.InvoiceId, notes, onlyOnce: isRepeat);
    }

    private async Task TellAboutUnknownOutcomeAsync(Guid invoiceId, bool isRepeat, CancellationToken cancellationToken)
    {
        var notes = (await GetOpenCardsAsync(invoiceId, cancellationToken))
            .Where(card => card.Status == GiftCardStatus.Suspended)
            .Select(card => $"The payment dispute has ended, but not as won or lost, so {Describe(card)} stays suspended. If the customer may use it, activate it under Gift cards.")
            .ToList();
        if (purchasedGiftCardService != null &&
            (await purchasedGiftCardService.GetWaitingAsync(invoiceId, cancellationToken)).Any(card => card.UnclearRefundAmount == null))
        {
            notes.Add("The payment dispute has ended, but not as won or lost, so the gift cards that waited for it were not issued. If the customer should get them, press \"Issue gift card\" on this order.");
        }

        await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId, notes, onlyOnce: isRepeat);
    }

    /// <summary>
    /// Store credit issued for a return on this invoice is not revoked automatically when a chargeback is lost,
    /// because it may share a reloadable customer store-credit balance. Alert staff so they can review and suspend it.
    /// </summary>
    private async Task WarnAboutReturnStoreCreditAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        List<(Guid GiftCardId, string RmaNumber, decimal RefundAmount)> storeCreditReturns;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            storeCreditReturns = (await scope.ExecuteWithContextAsync(async db => await db.Returns
                .AsNoTracking()
                .Where(r => r.InvoiceId == invoiceId &&
                            r.Status == ReturnStatus.Completed &&
                            r.GiftCardId != null &&
                            r.RefundPaymentId == null)
                .Select(r => new { GiftCardId = r.GiftCardId!.Value, r.RmaNumber, r.RefundAmount })
                .ToListAsync(cancellationToken)))
                .Select(r => (r.GiftCardId, r.RmaNumber, r.RefundAmount))
                .ToList();
            scope.Complete();
        }

        if (storeCreditReturns.Count == 0)
        {
            return;
        }

        List<string> notes = [];
        foreach (var group in storeCreditReturns.GroupBy(r => r.GiftCardId))
        {
            var card = await giftCardService.GetGiftCardAsync(group.Key, cancellationToken);
            if (card == null || card.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired)
            {
                continue;
            }

            var rmas = string.Join(", ", group.Select(r => r.RmaNumber).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct());
            var returnLabel = string.IsNullOrWhiteSpace(rmas) ? "a return on this order" : $"return {rmas}";
            var creditedTotal = group.Sum(r => r.RefundAmount);
            var masked = giftCardService.MaskCode(card.Code);

            notes.Add(card.CurrentBalance > 0m
                ? FormattableString.Invariant(
                    $"A payment dispute was lost on this invoice, but store credit {masked} ({card.CurrentBalance:0.00} {card.CurrencyCode} remaining; {creditedTotal:0.00} {card.CurrencyCode} issued for {returnLabel}) is still usable. Review and suspend or adjust it under Gift cards if needed.")
                : FormattableString.Invariant(
                    $"A payment dispute was lost on this invoice, and store credit {masked} ({creditedTotal:0.00} {card.CurrencyCode} issued for {returnLabel}) has already been used. Review under Gift cards."));
        }

        await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId, notes, onlyOnce: true);
    }

    // Store credit, for example for a return, was not bought on this invoice.
    private async Task<List<GiftCard>> GetOpenCardsAsync(Guid invoiceId, CancellationToken cancellationToken) =>
        (await giftCardService.GetGiftCardsBySourceInvoiceAsync(invoiceId, cancellationToken))
        .Where(c => c.CardType != GiftCardType.StoreCredit && c.Status is not (GiftCardStatus.Cancelled or GiftCardStatus.Expired))
        .ToList();

    private bool WasSaved(CrudResult<GiftCard> result, GiftCard card)
    {
        if (!result.Success)
        {
            _hasUnsavedCard = true;
            logger.LogWarning(
                "Gift card {GiftCardId} of invoice {InvoiceId} could not be changed: {Error}",
                card.Id,
                card.SourceInvoiceId,
                result.Messages.FirstOrDefault()?.Message);
        }

        return result.Success;
    }

    private static bool IsSpent(GiftCard card) => card.CurrentBalance < card.InitialBalance;

    private string Describe(GiftCard card) =>
        FormattableString.Invariant($"gift card {giftCardService.MaskCode(card.Code)} ({card.CurrentBalance:0.00} {card.CurrencyCode})");

    private string DescribeSpent(GiftCard card, string reason) =>
        FormattableString.Invariant(
            $"Purchased gift card {giftCardService.MaskCode(card.Code)} had {card.InitialBalance - card.CurrentBalance:0.00} {card.CurrencyCode} already spent (remaining {card.CurrentBalance:0.00} of {card.InitialBalance:0.00} {card.CurrencyCode}) and was suspended for merchant review ({reason}).");

    private string DescribeStillSuspended(GiftCard card, PurchasedGiftCardReviewTrigger trigger) =>
        $"The payment dispute {(trigger == PurchasedGiftCardReviewTrigger.DisputeWon ? "was won" : "has ended")}, but {Describe(card)} stays suspended, because something else suspended it too. If the customer may use it, activate it under Gift cards.";
}
