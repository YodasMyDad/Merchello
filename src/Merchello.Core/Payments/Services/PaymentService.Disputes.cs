using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The chargebacks that a lost dispute takes from an invoice, and that a won appeal gives back.
/// </summary>
public partial class PaymentService
{
    /// <summary>Between the reference of a chargeback and its number, when one dispute was lost more than once.</summary>
    private const char RepeatedChargebackSeparator = '#';

    private static bool IsLostDisputeOutcome(string? outcome) =>
        string.Equals(outcome?.Trim(), "lost", StringComparison.OrdinalIgnoreCase);

    private static bool IsWonDisputeOutcome(string? outcome) =>
        string.Equals(outcome?.Trim(), "won", StringComparison.OrdinalIgnoreCase);

    private static string GetChargebackTransactionId(Payment payment, string? disputeId)
    {
        var id = disputeId != null ? $"CHB-{disputeId}" : $"CHB-{payment.Id:N}";
        return id.Length > 350 ? id[..350] : id;
    }

    private static async Task<List<Payment>> GetChargebacksOfDisputeAsync(
        MerchelloDbContext db,
        Guid paymentId,
        string chargebackTransactionId,
        CancellationToken cancellationToken) =>
        (await db.Payments
            .Where(p => p.ParentPaymentId == paymentId && p.PaymentType == PaymentType.Chargeback)
            .ToListAsync(cancellationToken))
        .Where(p => IsChargeback(p, chargebackTransactionId))
        .ToList();

    /// <summary>Whether this is the chargeback with that reference, or a later one of the same dispute.</summary>
    private static bool IsChargeback(Payment payment, string chargebackTransactionId) =>
        payment.TransactionId == chargebackTransactionId ||
        payment.TransactionId?.StartsWith($"{chargebackTransactionId}{RepeatedChargebackSeparator}", StringComparison.Ordinal) == true;

    /// <summary>
    /// The dispute that staff settle. A payment can have more than one, and an earlier one can have a chargeback of its own.
    /// So an open dispute comes first, then the one whose outcome nobody knows, and only then the lost one.
    /// </summary>
    private static string? FindDisputeToResolve(Payment payment, Invoice? invoice, Payment? activeChargeback, bool isLost)
    {
        if (payment.IsDisputed)
        {
            return invoice != null ? DisputeHistory.FindOpenDisputeId(invoice.ExtendedData, payment.Id) : null;
        }

        var latest = invoice != null ? DisputeHistory.FindLatestDisputeId(invoice.ExtendedData, payment.Id) : null;
        var lost = ExtractDisputeIdFromChargeback(activeChargeback);
        return isLost || IsLostDisputeOutcome(payment.DisputeStatus) ? lost ?? latest : latest ?? lost;
    }

    /// <summary>
    /// Whether the payment has an open dispute next to the one of the webhook. A dispute that an earlier version opened has
    /// no entry, and is taken for the one of the webhook.
    /// </summary>
    private static bool IsAnotherDisputeOpen(
        Payment payment,
        Invoice? invoice,
        string? disputeId,
        RecordPaymentDisputeParameters parameters) =>
        !IsUnnamedDispute(payment, disputeId, parameters) &&
        IsAnotherDisputeOpen(payment, invoice, disputeId!, parameters.OriginalTransactionId);

    private static bool IsAnotherDisputeOpen(Payment payment, Invoice? invoice, string disputeId, string? paymentReference = null) =>
        invoice != null &&
        DisputeHistory.FindOpenDisputeIds(invoice.ExtendedData, payment.Id).Any(id =>
            !string.Equals(id, disputeId, StringComparison.OrdinalIgnoreCase) && !IsPaymentReference(id, payment, paymentReference));

    /// <summary>Whether nobody can tell which dispute of the payment it is.</summary>
    private static bool IsUnnamedDispute(Payment payment, string? disputeId, RecordPaymentDisputeParameters parameters) =>
        parameters.IsUnnamedDispute ||
        disputeId == null ||
        IsPaymentReference(disputeId, payment, parameters.OriginalTransactionId);

    /// <summary>Some gateways give the reference of the payment when they have none for the dispute.</summary>
    private static bool IsPaymentReference(string disputeId, Payment payment, string? paymentReference) =>
        string.Equals(disputeId, payment.TransactionId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(disputeId, paymentReference?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Takes a chargeback back, because the dispute was won after all. The row stays, but as one that did not go through, so
    /// nothing counts it.
    /// </summary>
    private void ReverseChargeback(Payment chargeback, Invoice? invoice, string? disputeId, string? author = null)
    {
        chargeback.PaymentSuccess = false;
        chargeback.DisputeStatus = "won";
        var description = $"{chargeback.Description} - taken back, because the dispute was won";
        chargeback.Description = description.Length > 1000 ? description[..1000] : description;

        var amount = _currencyService.FormatAmount(Math.Abs(chargeback.Amount), chargeback.CurrencyCode);
        invoice?.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = string.IsNullOrWhiteSpace(author) ? "System" : author.Trim(),
            VisibleToCustomer = false,
            Description = $"Payment dispute {disputeId ?? chargeback.ParentPaymentId?.ToString("N")} was won after it had been lost, so the chargeback of {amount} no longer counts and the money counts as received again. An order that is still on hold for the dispute stays on hold until you release it."
        });

        logger.LogWarning(
            "Took back chargeback {ChargebackPaymentId} of {Amount} for payment {PaymentId} (InvoiceId={InvoiceId}, DisputeId={DisputeId}): the dispute was won after it had been lost.",
            chargeback.Id,
            amount,
            chargeback.ParentPaymentId,
            chargeback.InvoiceId,
            disputeId);
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment?>> ResolvePaymentDisputeManuallyAsync(
        ResolvePaymentDisputeParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment?>();
        var isWon = IsWonDisputeOutcome(parameters.Outcome);
        var isLost = IsLostDisputeOutcome(parameters.Outcome);
        if (!isWon && !isLost)
        {
            result.AddErrorMessage("Dispute resolution outcome must be 'won' or 'lost'.");
            return result;
        }

        if (isLost && parameters.Amount.HasValue && parameters.Amount.Value <= 0m)
        {
            result.AddErrorMessage("Chargeback amount must be greater than zero.");
            return result;
        }

        Guid? lockInvoiceId;
        using (var lookupScope = efCoreScopeProvider.CreateScope())
        {
            var lookupPayment = await lookupScope.ExecuteWithContextAsync(db =>
                db.Payments
                    .AsNoTracking()
                    .Where(p => p.Id == parameters.PaymentId)
                    .Select(p => new { p.InvoiceId, p.PaymentType })
                    .FirstOrDefaultAsync(cancellationToken));
            lookupScope.Complete();

            if (lookupPayment == null)
            {
                result.AddErrorMessage("Payment not found.");
                return result;
            }

            if (lookupPayment.PaymentType != PaymentType.Payment)
            {
                result.AddErrorMessage("Only original payments can have disputes resolved.");
                return result;
            }

            lockInvoiceId = lookupPayment.InvoiceId;
        }

        var normalizedOutcome = isWon ? "won" : "lost";
        var staffAuthor = string.IsNullOrWhiteSpace(parameters.ResolvedBy) ? "Staff" : parameters.ResolvedBy.Trim();
        var trimmedReason = string.IsNullOrWhiteSpace(parameters.Reason) ? null : parameters.Reason.Trim();

        Payment? updatedPayment = null;
        Payment? reversedChargeback = null;
        string? resolvedDisputeId = null;
        string? previousStatus = null;
        decimal? resolvedAmount = null;
        var isAnotherOpen = false;

        await InvoicePaymentLocks.ExecuteLockedAsync(lockInvoiceId.Value, () => SaveWithRetryAsync(result, async () =>
        {
            updatedPayment = null;
            reversedChargeback = null;
            resolvedDisputeId = null;
            previousStatus = null;
            resolvedAmount = null;

            using var scope = efCoreScopeProvider.CreateScope();
            var committed = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, lockInvoiceId.Value, cancellationToken);

                var payment = await db.Payments.FirstOrDefaultAsync(
                    p => p.Id == parameters.PaymentId,
                    cancellationToken);
                if (payment == null)
                {
                    result.AddErrorMessage("Payment not found.");
                    return false;
                }

                if (payment.PaymentType != PaymentType.Payment)
                {
                    result.AddErrorMessage("Only original payments can have disputes resolved.");
                    return false;
                }

                var owningInvoice = await db.Invoices.FirstOrDefaultAsync(
                    i => i.Id == payment.InvoiceId,
                    cancellationToken);

                var allChargebacks = await db.Payments
                    .Where(p => p.ParentPaymentId == payment.Id && p.PaymentType == PaymentType.Chargeback)
                    .OrderByDescending(p => p.DateCreated)
                    .ToListAsync(cancellationToken);

                var activeChargeback = allChargebacks.FirstOrDefault(p => p.PaymentSuccess);
                var isResolvedUnknown = string.Equals(payment.DisputeStatus, "resolved_unknown", StringComparison.OrdinalIgnoreCase);

                // Whatever a later dispute did to the status of the payment: this one was lost, and can still be won.
                var isLostWithActiveChargeback = !payment.IsDisputed && !isResolvedUnknown && activeChargeback != null;

                if (isWon)
                {
                    if (!payment.IsDisputed && !isResolvedUnknown && !isLostWithActiveChargeback)
                    {
                        result.AddErrorMessage("This payment does not have an open dispute or active chargeback to mark as won.");
                        return false;
                    }
                }
                else
                {
                    if (!payment.IsDisputed && !isResolvedUnknown)
                    {
                        result.AddErrorMessage("This payment does not have an open dispute to mark as lost.");
                        return false;
                    }
                }

                var nowUtc = DateTime.UtcNow;
                previousStatus = isLostWithActiveChargeback
                    ? "lost"
                    : payment.IsDisputed ? "open" : (string.IsNullOrWhiteSpace(payment.DisputeStatus) ? "open" : payment.DisputeStatus);

                var disputeId = FindDisputeToResolve(payment, owningInvoice, activeChargeback, isLostWithActiveChargeback) ?? $"manual-{payment.Id:N}";
                resolvedDisputeId = disputeId;

                var chargebackTxId = GetChargebackTransactionId(payment, disputeId);
                var chargebacksOfDispute = allChargebacks.Where(p => IsChargeback(p, chargebackTxId)).ToList();
                var history = owningInvoice != null
                    ? DisputeHistory.Read(owningInvoice.ExtendedData, payment.Id, disputeId)
                    : null;

                isAnotherOpen = payment.IsDisputed && IsAnotherDisputeOpen(payment, owningInvoice, disputeId);
                if (!isAnotherOpen)
                {
                    payment.IsDisputed = false;
                    payment.DisputeStatus = normalizedOutcome;
                }

                payment.DateDisputedUtc ??= nowUtc;

                Payment? pendingChargebackPayment = null;
                if (isWon)
                {
                    var chargebackToReverse = isLostWithActiveChargeback
                        ? activeChargeback
                        : chargebacksOfDispute.FirstOrDefault(p => p.PaymentSuccess);
                    if (chargebackToReverse != null)
                    {
                        ReverseChargeback(chargebackToReverse, owningInvoice, disputeId, staffAuthor);
                        reversedChargeback = chargebackToReverse;
                        resolvedAmount = Math.Abs(chargebackToReverse.Amount);
                    }
                }
                else if (payment.PaymentSuccess &&
                         payment.CaptureStatus == PaymentCaptureStatus.Captured)
                {
                    var invoiceCurrency = !string.IsNullOrWhiteSpace(owningInvoice?.CurrencyCode)
                        ? owningInvoice.CurrencyCode
                        : (!string.IsNullOrWhiteSpace(payment.CurrencyCode) ? payment.CurrencyCode : _settings.StoreCurrencyCode);
                    var storeCurrencyCode = !string.IsNullOrWhiteSpace(owningInvoice?.StoreCurrencyCode)
                        ? owningInvoice.StoreCurrencyCode
                        : _settings.StoreCurrencyCode;

                    var rawIdempotencyKey = $"chargeback:{payment.Id:N}:{disputeId}";
                    var chargebackIdempotencyKey = rawIdempotencyKey.Length > 256
                        ? rawIdempotencyKey[..256]
                        : rawIdempotencyKey;

                    var reversedCount = chargebacksOfDispute.Count(p => !p.PaymentSuccess);
                    if (reversedCount > 0)
                    {
                        chargebackTxId += $"{RepeatedChargebackSeparator}{reversedCount + 1}";
                        chargebackIdempotencyKey += $"{RepeatedChargebackSeparator}{reversedCount + 1}";
                    }

                    var duplicateChargebackExists = await db.Payments
                        .AsNoTracking()
                        .AnyAsync(
                            p => p.TransactionId == chargebackTxId || p.IdempotencyKey == chargebackIdempotencyKey,
                            cancellationToken);

                    if (!duplicateChargebackExists)
                    {
                        var existingChildReversals = await db.Payments
                            .AsNoTracking()
                            .Where(p => p.ParentPaymentId == payment.Id &&
                                        p.PaymentSuccess &&
                                        (p.PaymentType == PaymentType.Refund ||
                                         p.PaymentType == PaymentType.PartialRefund ||
                                         p.PaymentType == PaymentType.Chargeback))
                            .Select(p => p.Amount)
                            .ToListAsync(cancellationToken);

                        var alreadyReversed = _currencyService.Round(
                            existingChildReversals.Sum(Math.Abs),
                            invoiceCurrency);
                        var remainingReversible = Math.Max(
                            0m,
                            _currencyService.Round(payment.Amount - alreadyReversed, invoiceCurrency));

                        if (parameters.Amount.HasValue &&
                            _currencyService.Round(parameters.Amount.Value, invoiceCurrency) > remainingReversible)
                        {
                            result.AddErrorMessage(
                                $"Chargeback amount exceeds the remaining reversible amount ({_currencyService.FormatAmount(remainingReversible, invoiceCurrency)}).");
                            return false;
                        }

                        var chargebackAmount = parameters.Amount.HasValue
                            ? Math.Min(_currencyService.Round(parameters.Amount.Value, invoiceCurrency), remainingReversible)
                            : remainingReversible;

                        if (chargebackAmount > 0m)
                        {
                            var chargebackPayment = paymentFactory.CreateChargeback(
                                originalPayment: payment,
                                chargebackAmount: chargebackAmount,
                                reason: trimmedReason ?? payment.DisputeReason ?? "Dispute marked lost by staff",
                                transactionId: chargebackTxId,
                                currencyCode: invoiceCurrency,
                                storeCurrencyCode: storeCurrencyCode,
                                pricingExchangeRate: owningInvoice?.PricingExchangeRate,
                                disputeId: disputeId,
                                webhookEventId: null,
                                idempotencyKey: chargebackIdempotencyKey);

                            db.Payments.Add(chargebackPayment);
                            pendingChargebackPayment = chargebackPayment;
                            resolvedAmount = chargebackAmount;
                        }
                    }
                }

                history?.AddOutcome(normalizedOutcome, nowUtc);

                if (trimmedReason != null && !isAnotherOpen)
                {
                    payment.DisputeReason = trimmedReason.Length > 500 ? trimmedReason[..500] : trimmedReason;
                }

                if (owningInvoice != null)
                {
                    var outcomeLabel = isWon ? "won" : "lost";
                    var amountNote = resolvedAmount is > 0m
                        ? $" ({_currencyService.FormatAmount(resolvedAmount.Value, owningInvoice.CurrencyCode)})"
                        : string.Empty;
                    var reasonNote = trimmedReason != null ? $" Reason: {trimmedReason}" : string.Empty;
                    var openNote = isAnotherOpen ? " Another dispute of this payment is still open." : string.Empty;
                    owningInvoice.Notes.Add(new InvoiceNote
                    {
                        DateCreated = nowUtc,
                        Author = staffAuthor,
                        VisibleToCustomer = false,
                        Description = $"Dispute {disputeId} on payment {payment.Id:N} manually marked as {outcomeLabel}{amountNote} by {staffAuthor}.{openNote}{reasonNote}"
                    });
                    owningInvoice.DateUpdated = nowUtc;
                }

                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException dbEx) when (pendingChargebackPayment != null &&
                                                     !TransientDatabaseRetry.IsTransient(dbEx))
                {
                    var existingChargeback = await db.Payments
                        .AsNoTracking()
                        .FirstOrDefaultAsync(
                            p => p.IdempotencyKey == pendingChargebackPayment.IdempotencyKey ||
                                 p.TransactionId == pendingChargebackPayment.TransactionId,
                            cancellationToken);
                    if (existingChargeback == null)
                    {
                        throw;
                    }

                    db.Entry(pendingChargebackPayment).State = EntityState.Detached;
                    await db.SaveChangesAsync(cancellationToken);
                }

                payment.Invoice ??= owningInvoice!;
                updatedPayment = payment;
                result.ResultObject = payment;
                return true;
            });

            if (committed)
            {
                scope.Complete();
            }
        }, "Manually resolving a payment dispute", cancellationToken), cancellationToken);

        if (updatedPayment != null && resolvedDisputeId != null)
        {
            try
            {
                await notificationPublisher.PublishAsync(
                    new PaymentDisputeResolvedNotification(
                        updatedPayment,
                        resolvedDisputeId,
                        normalizedOutcome,
                        resolvedAmount)
                    {
                        ReversedChargeback = reversedChargeback,
                        PreviousStatus = previousStatus
                    },
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error publishing manual dispute resolution notification for payment {PaymentId}. Dispute state remains committed.",
                    updatedPayment.Id);
            }
        }

        return result;
    }

    private static string? ExtractDisputeIdFromChargeback(Payment? chargeback)
    {
        var txId = chargeback?.TransactionId;
        if (string.IsNullOrWhiteSpace(txId) || !txId.StartsWith("CHB-", StringComparison.Ordinal))
        {
            return null;
        }

        var id = txId["CHB-".Length..];
        var sep = id.LastIndexOf(RepeatedChargebackSeparator);
        if (sep > 0)
        {
            id = id[..sep];
        }

        return string.IsNullOrWhiteSpace(id) ? null : id;
    }
}

