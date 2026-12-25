using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Saves refunds that a gateway made for us.
/// </summary>
public partial class PaymentService
{
    private const int MaxRecordAttempts = 3;

    /// <summary>
    /// Saves a refund that the gateway has just made. Its webhook can be faster, and can have saved it already.
    /// </summary>
    /// <returns>The refund on record, and whether it was there before.</returns>
    private async Task<(Payment Refund, bool WasRecorded)> RecordSentRefundAsync(
        Payment originalPayment,
        RefundAttempt attempt,
        RefundResult sent,
        decimal requestedAmount,
        string reason,
        bool isPartialRefund,
        string effectiveStoreCurrency)
    {
        (Payment, bool) recorded = default;
        for (var number = 1; ; number++)
        {
            try
            {
                await TransientDatabaseRetry.ExecuteAsync(SaveAsync, logger, $"Saving a refund of invoice {originalPayment.InvoiceId}", CancellationToken.None);
                return recorded;
            }
            catch (DbUpdateException ex) when (number < MaxRecordAttempts)
            {
                // Another order can have taken the key or the ID a moment ago. The next look sees that.
                logger.LogWarning(ex, "A refund of payment {PaymentId} could not be saved (attempt {Number}). Trying again.", originalPayment.Id, number);
            }
        }

        async Task SaveAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            recorded = await scope.ExecuteWriteWithContextAsync(db =>
                SaveSentRefundAsync(db, originalPayment, attempt, sent, requestedAmount, reason, isPartialRefund, effectiveStoreCurrency));
            scope.Complete();
        }
    }

    private async Task<(Payment Refund, bool WasRecorded)> SaveSentRefundAsync(
        MerchelloDbContext db,
        Payment originalPayment,
        RefundAttempt attempt,
        RefundResult sent,
        decimal requestedAmount,
        string reason,
        bool isPartialRefund,
        string effectiveStoreCurrency)
    {
        var none = CancellationToken.None;
        await OrderRowLock.AcquireInvoiceAsync(db, originalPayment.InvoiceId, none);
        var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == originalPayment.InvoiceId, none);
        var transactionId = sent.RefundTransactionId;
        var existing = await db.Payments
            .FirstOrDefaultAsync(p =>
                p.InvoiceId == originalPayment.InvoiceId &&
                p.ParentPaymentId == originalPayment.Id &&
                (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) &&
                ((!string.IsNullOrEmpty(transactionId) && p.TransactionId == transactionId) ||
                 p.IdempotencyKey == attempt.Key),
                none);
        if (existing != null)
        {
            if (string.IsNullOrEmpty(existing.IdempotencyKey))
            {
                existing.IdempotencyKey = await GetFreeKeyAsync(db, attempt.Key, none);
            }

            if (invoice != null)
            {
                RefundAttempts.MarkMade(invoice, attempt, existing);
            }

            await db.SaveChangesAsync(none);
            logger.LogInformation(
                "Reconciled refund {RefundId} already recorded by concurrent webhook for payment {PaymentId} (TransactionId={TransactionId}).",
                existing.Id, originalPayment.Id, transactionId);
            return (existing, true);
        }

        var currency = !string.IsNullOrWhiteSpace(originalPayment.CurrencyCode)
            ? originalPayment.CurrencyCode
            : (invoice?.CurrencyCode ?? effectiveStoreCurrency);
        var refund = paymentFactory.CreateRefund(
            originalPayment: originalPayment,
            refundAmount: sent.AmountRefunded is { } refunded and > 0m ? _currencyService.Round(refunded, currency) : requestedAmount,
            reason: reason,
            transactionId: await GetFreeTransactionIdAsync(db, transactionId),
            currencyCode: currency,
            storeCurrencyCode: invoice?.StoreCurrencyCode ?? effectiveStoreCurrency,
            pricingExchangeRate: invoice?.PricingExchangeRate,
            isPartialRefund: isPartialRefund);
        refund.IdempotencyKey = await GetFreeKeyAsync(db, attempt.Key, none);
        if (invoice != null)
        {
            ApplyEarlierReport(invoice, attempt, refund);
        }

        await RefundedMoney.KeepAsync(db, this, invoice, refund, none);
        db.Payments.Add(refund);
        await db.SaveChangesAsync(none);
        logger.LogInformation(
            "Refund recorded: {RefundId} for payment {PaymentId}, amount {Amount}, reason: {Reason}",
            refund.Id, originalPayment.Id, requestedAmount, reason);
        return (refund, false);
    }

    /// <summary>
    /// A gateway that gets the same request again gives its first answer. If it has reported since then that this refund
    /// failed, that counts, and not the old answer.
    /// </summary>
    private void ApplyEarlierReport(Invoice invoice, RefundAttempt attempt, Payment refund)
    {
        var report = RefundAttempts.FindReport(invoice, refund.TransactionId);
        if (report is { IsReportedMade: false, IsUnknown: false })
        {
            RefundAttempts.MarkNotMade(refund);
            AddStaffNote(
                invoice,
                $"The refund of {FormatRefund(refund)} is the one that {refund.PaymentProviderAlias} reported as failed ({refund.TransactionId}). The customer has not been refunded; refund it again.");
        }

        RefundAttempts.MarkMade(invoice, attempt, refund);
        if (report is { IsReportedMade: false, IsUnknown: true })
        {
            RefundAttempts.Question(invoice, refund);
        }
    }

    /// <summary>
    /// The gateway's ID, or a made-up one when another payment or refund has that ID: IDs are unique.
    /// </summary>
    private async Task<string> GetFreeTransactionIdAsync(MerchelloDbContext db, string? transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return transactionId!;
        }

        if (!await db.Payments.AnyAsync(p => p.TransactionId == transactionId))
        {
            return transactionId;
        }

        logger.LogWarning("Another payment has transaction ID {TransactionId}, so the refund is saved without it.", transactionId);
        return RefundTransactionIds.MakeUp();
    }
}
