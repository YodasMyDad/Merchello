using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.GiftCards.Handlers;

/// <summary>
/// Claws back (cancels or suspends) gift cards purchased on an invoice when that purchasing invoice
/// is refunded, cancelled, or enters a payment dispute, preventing buyers from spending gift cards
/// whose purchase funds were reversed.
/// </summary>
[NotificationHandlerPriority(1560)]
public class GiftCardRefundClawbackHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    IGiftCardService giftCardService,
    ILogger<GiftCardRefundClawbackHandler> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<PaymentDisputeOpenedNotification>,
      INotificationAsyncHandler<PaymentDisputeResolvedNotification>
{
    private enum ClawbackTrigger
    {
        Refund,
        Cancellation,
        Dispute,
        ChargebackLost
    }

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken)
        => HandleClawbackAsync(notification.OriginalPayment.InvoiceId, ClawbackTrigger.Refund, cancellationToken);

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken)
        => HandleClawbackAsync(notification.Invoice.Id, ClawbackTrigger.Cancellation, cancellationToken);

    public Task HandleAsync(PaymentDisputeOpenedNotification notification, CancellationToken cancellationToken)
        => HandleClawbackAsync(notification.Payment.InvoiceId, ClawbackTrigger.Dispute, cancellationToken);

    public Task HandleAsync(PaymentDisputeResolvedNotification notification, CancellationToken cancellationToken)
    {
        if (!string.Equals(notification.Outcome?.Trim(), "lost", StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        return HandleClawbackAsync(notification.Payment.InvoiceId, ClawbackTrigger.ChargebackLost, cancellationToken);
    }

    private async Task HandleClawbackAsync(
        Guid invoiceId,
        ClawbackTrigger trigger,
        CancellationToken cancellationToken)
    {
        if (invoiceId == Guid.Empty)
        {
            return;
        }

        try
        {
            await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
            {
                // Exclude Store Credit cards (such as RMA-issued store credit refunds):
                // only genuine purchased gift cards are subject to purchase-invoice refund/dispute clawback.
                var issuedCards = (await giftCardService.GetGiftCardsBySourceInvoiceAsync(invoiceId, cancellationToken))
                    .Where(c => c.CardType != GiftCardType.StoreCredit)
                    .ToList();
                if (issuedCards.Count == 0)
                {
                    return;
                }

                Invoice? invoice;
                using (var readScope = efCoreScopeProvider.CreateScope())
                {
                    invoice = await readScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .Include(i => i.Payments)
                            .Include(i => i.Orders!)
                                .ThenInclude(o => o.LineItems)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken));
                    readScope.Complete();
                }

                if (invoice == null)
                {
                    return;
                }

                var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    invoice.StoreId,
                    multiStoreService,
                    cancellationToken);
                using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

                var suspendOnly = trigger == ClawbackTrigger.Dispute;
                if (trigger == ClawbackTrigger.Refund)
                {
                    var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                    {
                        Payments = invoice.Payments ?? [],
                        InvoiceTotal = invoice.Total,
                        CurrencyCode = invoice.CurrencyCode,
                        StoreCurrencyCode = invoice.StoreCurrencyCode
                    });

                    if (paymentStatus.Status == InvoicePaymentStatus.PartiallyRefunded)
                    {
                        var totalPurchasedGiftCardValue = issuedCards.Sum(c => c.InitialBalance);
                        // Only suspend on partial refunds when the refund eats into purchased gift card value
                        // (or when all items on the invoice are gift cards).
                        var nonGiftCardTotal = Math.Max(0m, invoice.Total - totalPurchasedGiftCardValue);
                        if (paymentStatus.TotalRefunded <= nonGiftCardTotal)
                        {
                            return;
                        }

                        suspendOnly = true;
                    }
                    else if (paymentStatus.Status != InvoicePaymentStatus.Refunded)
                    {
                        return;
                    }
                }

                var reason = trigger switch
                {
                    ClawbackTrigger.Cancellation => "Purchasing invoice was cancelled",
                    ClawbackTrigger.Dispute => "Payment dispute opened on purchasing invoice",
                    ClawbackTrigger.ChargebackLost => "Chargeback lost on purchasing invoice",
                    _ => suspendOnly
                        ? "Partial refund affected purchased gift card value on purchasing invoice"
                        : "Purchasing invoice was refunded"
                };

                var reviewNotes = new List<string>();
                foreach (var card in issuedCards)
                {
                    if (card.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired)
                    {
                        continue;
                    }

                    var isPartiallyOrFullySpent = card.CurrentBalance < card.InitialBalance;
                    var maskedCode = giftCardService.MaskCode(card.Code);

                    if (!suspendOnly && !isPartiallyOrFullySpent)
                    {
                        var cancelResult = await giftCardService.CancelGiftCardAsync(card.Id, reason, "System", cancellationToken);
                        if (!cancelResult.Success)
                        {
                            logger.LogWarning(
                                "Failed to cancel purchased gift card {GiftCardId} on invoice {InvoiceId}: {Error}",
                                card.Id,
                                invoiceId,
                                cancelResult.Messages.FirstOrDefault()?.Message);
                        }
                        else
                        {
                            logger.LogInformation(
                                "Cancelled unspent purchased gift card {GiftCardId} ({MaskedCode}) on invoice {InvoiceId} due to {Trigger}.",
                                card.Id,
                                maskedCode,
                                invoiceId,
                                trigger);
                        }
                    }
                    else
                    {
                        if (card.Status != GiftCardStatus.Suspended)
                        {
                            var suspendReason = isPartiallyOrFullySpent
                                ? $"{reason} (partially spent; merchant review required)"
                                : reason;
                            var suspendResult = await giftCardService.SuspendGiftCardAsync(card.Id, suspendReason, "System", cancellationToken);
                            if (!suspendResult.Success)
                            {
                                logger.LogWarning(
                                    "Failed to suspend purchased gift card {GiftCardId} on invoice {InvoiceId}: {Error}",
                                    card.Id,
                                    invoiceId,
                                    suspendResult.Messages.FirstOrDefault()?.Message);
                            }
                        }

                        if (isPartiallyOrFullySpent)
                        {
                            var spentAmount = Math.Max(0m, card.InitialBalance - card.CurrentBalance);
                            reviewNotes.Add(
                                $"Purchased gift card {maskedCode} had {spentAmount:0.00} {card.CurrencyCode} already spent (remaining {card.CurrentBalance:0.00} of {card.InitialBalance:0.00} {card.CurrencyCode}) and was suspended for merchant review ({reason}).");
                        }
                        else if (trigger == ClawbackTrigger.Dispute)
                        {
                            reviewNotes.Add(
                                $"Purchased gift card {maskedCode} ({card.CurrentBalance:0.00} {card.CurrencyCode}) was suspended pending payment dispute resolution.");
                        }
                    }
                }

                if (reviewNotes.Count > 0)
                {
                    using var noteScope = efCoreScopeProvider.CreateScope();
                    await noteScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        var trackedInvoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
                        if (trackedInvoice == null)
                        {
                            return false;
                        }

                        var nowUtc = DateTime.UtcNow;
                        foreach (var noteText in reviewNotes)
                        {
                            trackedInvoice.Notes.Add(new InvoiceNote
                            {
                                DateCreated = nowUtc,
                                Author = "System",
                                VisibleToCustomer = false,
                                Description = noteText
                            });
                        }

                        trackedInvoice.DateUpdated = nowUtc;
                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    noteScope.Complete();
                }
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error executing gift card clawback for invoice {InvoiceId} ({Trigger})", invoiceId, trigger);
        }
    }
}
