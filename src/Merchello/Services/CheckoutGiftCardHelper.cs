using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Services;

/// <summary>
/// Shared single-source-of-truth helper for split-tender gift card verification,
/// attempt-scoped redemption, and atomic compensation (reversing BOTH the gift card balance
/// AND the recorded invoice payment row) across all storefront checkout payment paths.
/// </summary>
internal static class CheckoutGiftCardHelper
{

    internal sealed record RedeemedGiftCardEntry(
        Guid GiftCardId,
        decimal Amount,
        Guid? PaymentId,
        string TransactionReference);

    internal static bool InvoiceContainsGiftCardPurchase(Invoice invoice) =>
        invoice.Orders?.Any(o => o.LineItems?.Any(li => li.LineItemType == LineItemType.GiftCard) == true) == true;

    internal static decimal SumAppliedAmount(IEnumerable<AppliedGiftCardSessionItem> items) =>
        items.Sum(g => g.AppliedAmount);

    internal static decimal SumEffectiveCap(IEnumerable<AppliedGiftCardSessionItem> items) =>
        items.Sum(g =>
        {
            var cap = g.MaxApplyAmount is > 0m
                ? Math.Min(g.MaxApplyAmount.Value, g.AvailableBalance > 0m ? g.AvailableBalance : g.MaxApplyAmount.Value)
                : (g.AvailableBalance > 0m ? g.AvailableBalance : g.AppliedAmount);
            return Math.Max(0m, cap);
        });

    internal static async Task<decimal> EstimateVerifiedCoverageAsync(
        IGiftCardService giftCardService,
        Invoice invoice,
        CheckoutSession session,
        CancellationToken ct)
    {
        if (session.AppliedGiftCards.Count == 0 || InvoiceContainsGiftCardPurchase(invoice))
        {
            return 0m;
        }

        decimal verified = 0m;
        foreach (var gc in session.AppliedGiftCards)
        {
            var check = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, ct);
            if (!check.IsValid ||
                !string.Equals(check.CurrencyCode, invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var applyCap = gc.MaxApplyAmount is > 0m
                ? Math.Min(gc.MaxApplyAmount.Value, check.CurrentBalance)
                : check.CurrentBalance;
            verified += Math.Max(0m, applyCap);
        }

        return Math.Min(verified, invoice.Total);
    }

    internal static async Task<(bool Success, decimal RemainingBalanceDue, string? ErrorMessage)> RedeemSessionGiftCardsForInvoiceAsync(
        IGiftCardService giftCardService,
        IPaymentService paymentService,
        Invoice invoice,
        CheckoutSession session,
        List<RedeemedGiftCardEntry> redeemedTracker,
        CancellationToken ct)
    {
        if (session.AppliedGiftCards.Count == 0)
        {
            return (true, invoice.Total, null);
        }

        if (InvoiceContainsGiftCardPurchase(invoice))
        {
            return (false, invoice.Total, "Gift cards cannot be used to purchase other gift cards.");
        }

        return await InvoicePaymentLocks.ExecuteLockedAsync(invoice.Id, async () =>
        {
            var existingPayments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, ct)).ToList();
            var currentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = existingPayments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var remaining = currentStatus.BalanceDue;
            if (remaining <= 0m)
            {
                return (true, 0m, (string?)null);
            }

            // Track unrefunded gift-card payments already recorded on this invoice per GiftCardId
            // so retries (e.g., 3DS RequiresAction completion or browser Back) never double-debit the same card.
            var alreadyRedeemedByCard = new Dictionary<Guid, decimal>();
            foreach (var p in existingPayments.Where(p =>
                p.PaymentType == PaymentType.Payment &&
                p.PaymentSuccess &&
                p.CaptureStatus == PaymentCaptureStatus.Captured &&
                string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase)))
            {
                var parts = (p.TransactionId ?? string.Empty).Split(':');
                if (parts.Length < 2 || !Guid.TryParse(parts[1], out var existingCardId))
                {
                    continue;
                }

                var refundedForPayment = existingPayments
                    .Where(r => r.ParentPaymentId == p.Id && r.PaymentSuccess && r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                    .Sum(r => Math.Abs(r.Amount));
                var netActive = Math.Max(0m, p.Amount - refundedForPayment);
                if (netActive > 0m)
                {
                    alreadyRedeemedByCard[existingCardId] = alreadyRedeemedByCard.GetValueOrDefault(existingCardId) + netActive;
                }
            }

            var attemptId = Guid.NewGuid().ToString("N")[..12];

            foreach (var gc in session.AppliedGiftCards)
            {
                if (remaining <= 0m)
                {
                    break;
                }

                // Skip cards from a different display currency (e.g., customer switched currency after applying a card)
                if (!string.Equals(gc.CurrencyCode, invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var alreadyAppliedForCard = alreadyRedeemedByCard.GetValueOrDefault(gc.GiftCardId);
                decimal requested;

                if (gc.MaxApplyAmount is > 0m)
                {
                    var remainingForCap = Math.Max(0m, gc.MaxApplyAmount.Value - alreadyAppliedForCard);
                    if (remainingForCap <= 0m)
                    {
                        continue;
                    }

                    if (alreadyAppliedForCard > 0m)
                    {
                        // On 3DS/redirect retry, if this card was already drained on Attempt 1, skip cleanly.
                        var liveCheck = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, ct);
                        if (!liveCheck.IsValid || liveCheck.CurrentBalance <= 0m)
                        {
                            continue;
                        }

                        requested = Math.Min(Math.Min(remainingForCap, remaining), liveCheck.CurrentBalance);
                    }
                    else
                    {
                        requested = Math.Min(remainingForCap, remaining);
                    }
                }
                else
                {
                    if (alreadyAppliedForCard > 0m)
                    {
                        // Uncapped card was already applied on Attempt 1 (e.g., $30 card on $100 invoice before 3DS).
                        // Check live balance first so a depleted card is strictly idempotent on retry rather than failing.
                        var liveCheck = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, ct);
                        if (!liveCheck.IsValid || liveCheck.CurrentBalance <= 0m)
                        {
                            continue;
                        }

                        requested = Math.Min(remaining, liveCheck.CurrentBalance);
                    }
                    else
                    {
                        requested = remaining;
                    }
                }

                if (requested <= 0m)
                {
                    continue;
                }

                var txRef = $"gc-chk-{invoice.Id:N}-{gc.GiftCardId:N}-{attemptId}";
                var redemption = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
                {
                    Code = gc.Code,
                    Pin = gc.Pin,
                    Amount = requested,
                    CurrencyCode = invoice.CurrencyCode,
                    InvoiceId = invoice.Id,
                    TransactionReference = txRef,
                    Description = $"Redeemed for invoice {invoice.InvoiceNumber}"
                }, ct);

                if (!redemption.Success || redemption.GiftCard == null || redemption.Transaction == null || redemption.AmountRedeemed <= 0m)
                {
                    return (false, remaining, redemption.ErrorMessage ?? "Unable to redeem applied gift card.");
                }

                // The gift card debit has committed: recording its payment row must never be aborted by the
                // request token, and a failure must still hand the redemption to the caller's compensation.
                CrudResult<Payment> paymentRecord;
                try
                {
                    paymentRecord = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
                    {
                        InvoiceId = invoice.Id,
                        ProviderAlias = Constants.PaymentProviders.Aliases.GiftCard,
                        MethodAlias = Constants.PaymentProviders.Aliases.GiftCard,
                        MethodDisplayName = $"Gift Card ({gc.MaskedCode})",
                        TransactionId = $"gc:{redemption.GiftCard.Id:N}:{redemption.Transaction.Id:N}",
                        IdempotencyKey = PaymentIdempotencyKeyHelper.Normalize(txRef),
                        Amount = redemption.AmountRedeemed,
                        CurrencyCode = invoice.CurrencyCode,
                        CaptureStatus = PaymentCaptureStatus.Captured
                    }, CancellationToken.None);
                }
                catch (Exception)
                {
                    redeemedTracker.Add(new RedeemedGiftCardEntry(redemption.GiftCard.Id, redemption.AmountRedeemed, null, txRef));
                    return (false, remaining, "Failed to record gift card payment.");
                }

                if (!paymentRecord.Success)
                {
                    redeemedTracker.Add(new RedeemedGiftCardEntry(redemption.GiftCard.Id, redemption.AmountRedeemed, null, txRef));
                    return (false, remaining, paymentRecord.Messages.FirstOrDefault()?.Message ?? "Failed to record gift card payment.");
                }

                redeemedTracker.Add(new RedeemedGiftCardEntry(
                    redemption.GiftCard.Id,
                    redemption.AmountRedeemed,
                    paymentRecord.ResultObject?.Id,
                    txRef));
                remaining = Math.Max(0m, remaining - redemption.AmountRedeemed);
            }

            return (true, remaining, (string?)null);
        }, ct);
    }

    internal static async Task CompensateRedeemedGiftCardsAsync(
        IGiftCardService giftCardService,
        IPaymentService paymentService,
        ILogger logger,
        Guid invoiceId,
        List<RedeemedGiftCardEntry> redeemedTracker,
        CancellationToken ct)
    {
        if (redeemedTracker.Count == 0)
        {
            return;
        }

        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            foreach (var entry in redeemedTracker)
            {
                // 1. Void the recorded gift-card Payment row FIRST and fail closed if voiding fails.
                //    NEVER credit the gift card balance back while a Captured payment row stays active
                //    on the invoice (which would create a free-money double-value state).
                if (entry.PaymentId.HasValue)
                {
                    var voidSucceeded = false;
                    try
                    {
                        var voidPayment = await paymentService.VoidAuthorizationAsync(new VoidPaymentParameters
                        {
                            PaymentId = entry.PaymentId.Value,
                            Reason = "Automatic split-tender reversal after primary payment failed",
                            IsManualVoid = true,
                            AllowCapturedGiftCardReversal = true
                        }, ct);

                        if (voidPayment.Success)
                        {
                            voidSucceeded = true;
                        }
                        else
                        {
                            logger.LogCritical(
                                "CRITICAL: Failed to reverse gift card payment row {PaymentId} ({Amount}) on invoice {InvoiceId}: {Error}. Aborting gift card balance restoration to prevent double-value state.",
                                entry.PaymentId.Value,
                                entry.Amount,
                                invoiceId,
                                voidPayment.Messages.FirstOrDefault()?.Message);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogCritical(
                            ex,
                            "CRITICAL: Exception reversing gift card payment row {PaymentId} ({Amount}) on invoice {InvoiceId}. Aborting gift card balance restoration to prevent double-value state.",
                            entry.PaymentId.Value,
                            entry.Amount,
                            invoiceId);
                    }

                    if (!voidSucceeded)
                    {
                        continue;
                    }
                }

                // 2. Credit the gift card balance back idempotently using attempt-scoped TransactionReference
                try
                {
                    await giftCardService.RefundToGiftCardAsync(new RefundToGiftCardParameters
                    {
                        GiftCardId = entry.GiftCardId,
                        Amount = entry.Amount,
                        InvoiceId = invoiceId,
                        PaymentId = entry.PaymentId,
                        Description = "Automatic reversal after primary payment failed",
                        TransactionReference = $"gc-comp-{entry.TransactionReference}",
                        PerformedBy = "System"
                    }, ct);
                }
                catch (Exception ex)
                {
                    logger.LogCritical(
                        ex,
                        "CRITICAL: Failed to compensate gift card {GiftCardId} ({Amount}) after payment row {PaymentId} was voided on invoice {InvoiceId}",
                        entry.GiftCardId,
                        entry.Amount,
                        entry.PaymentId,
                        invoiceId);
                }
            }
        }, ct);
    }

    internal static async Task CompensateUnpaidInvoiceGiftCardPaymentsAsync(
        IGiftCardService giftCardService,
        IPaymentService paymentService,
        ILogger logger,
        Guid invoiceId,
        CancellationToken ct)
    {
        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            // Never reverse gift cards on an invoice that is already fully settled/paid (e.g. 100% gift-card order)
            var currentInvoiceStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, ct);
            if (currentInvoiceStatus is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Refunded or InvoicePaymentStatus.PartiallyRefunded)
            {
                return;
            }

            var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoiceId, ct)).ToList();
            var giftCardPayments = payments
                .Where(p =>
                    p.PaymentType == PaymentType.Payment &&
                    p.PaymentSuccess &&
                    p.CaptureStatus == PaymentCaptureStatus.Captured &&
                    string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (giftCardPayments.Count == 0)
            {
                return;
            }

            // Only reverse if the invoice still has no settled non-gift-card payment (i.e. cancelled before paying remainder)
            var hasOtherSettledPayment = payments.Any(p =>
                p.PaymentType == PaymentType.Payment &&
                p.PaymentSuccess &&
                !string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase));
            if (hasOtherSettledPayment)
            {
                return;
            }

            var entries = new List<RedeemedGiftCardEntry>();
            foreach (var gcPay in giftCardPayments)
            {
                var alreadyRefunded = payments
                    .Where(r => r.ParentPaymentId == gcPay.Id && r.PaymentSuccess && r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                    .Sum(r => Math.Abs(r.Amount));
                var unrefunded = gcPay.Amount - alreadyRefunded;
                if (unrefunded <= 0m)
                {
                    continue;
                }

                // TransactionId format: gc:{giftCardId:N}:{txId:N}
                var parts = (gcPay.TransactionId ?? string.Empty).Split(':');
                if (parts.Length < 2 || !Guid.TryParse(parts[1], out var giftCardId))
                {
                    continue;
                }

                var txRef = !string.IsNullOrWhiteSpace(gcPay.IdempotencyKey)
                    ? gcPay.IdempotencyKey
                    : $"gc-cancel-{gcPay.Id:N}";
                entries.Add(new RedeemedGiftCardEntry(giftCardId, unrefunded, gcPay.Id, txRef));
            }

            if (entries.Count > 0)
            {
                await CompensateRedeemedGiftCardsAsync(giftCardService, paymentService, logger, invoiceId, entries, ct);
            }
        }, ct);
    }
}
