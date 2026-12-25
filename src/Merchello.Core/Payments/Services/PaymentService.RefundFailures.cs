using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Refunds that a gateway accepted and that did not reach the customer, or may not have.
/// </summary>
public partial class PaymentService
{
    /// <inheritdoc />
    public async Task<CrudResult<Payment?>> RecordWebhookRefundFailureAsync(
        RecordWebhookRefundFailureParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment?>();
        var (originalPaymentId, invoiceId) = await FindFailedRefundAsync(parameters, cancellationToken);
        invoiceId ??= parameters.InvoiceId;
        if (!invoiceId.HasValue)
        {
            logger.LogWarning(
                "Refund failure webhook from {Provider} could not match an existing payment (RefundTx={RefundTx}, OriginalTx={OriginalTx}).",
                parameters.ProviderAlias, parameters.RefundTransactionId, parameters.OriginalTransactionId);
            result.AddWarningMessage("No matching payment found for refund failure webhook.");
            return result;
        }

        List<Payment> failedRefunds = [];
        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId.Value, () => TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            result = new CrudResult<Payment?>();
            using var scope = efCoreScopeProvider.CreateScope();
            failedRefunds = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId.Value, cancellationToken);
                List<Payment> failed = [];
                if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId.Value, cancellationToken) is not { } invoice)
                {
                    return failed;
                }

                if (RefundAttempts.IsKnownEvent(invoice, parameters.RefundTransactionId, parameters.WebhookEventId))
                {
                    result.AddWarningMessage("Refund failure already recorded.");
                    return failed;
                }

                failed = await ApplyRefundFailureAsync(db, invoice, originalPaymentId, parameters, result, cancellationToken);
                if (result.Success && !string.IsNullOrWhiteSpace(parameters.WebhookEventId))
                {
                    SaveReport(invoice, originalPaymentId, parameters);
                }

                await db.SaveChangesAsync(cancellationToken);
                return failed;
            });
            scope.Complete();
        }, logger, $"Recording a failed refund of invoice {invoiceId.Value}", cancellationToken), cancellationToken);

        foreach (var failedRefund in failedRefunds)
        {
            logger.LogError(
                "Refund {RefundTx} on invoice {InvoiceId} failed at {Provider}: {Reason}. The refund must be reissued.",
                parameters.RefundTransactionId, invoiceId.Value, parameters.ProviderAlias, parameters.Reason);
            await PublishRefundFailedAsync(failedRefund, parameters.Reason);
        }

        return result;
    }

    /// <summary>
    /// Finds the refunded payment and its invoice. The refund itself may not be on record yet, when the gateway is faster
    /// than the request that made it.
    /// </summary>
    private async Task<(Guid? OriginalPaymentId, Guid? InvoiceId)> FindFailedRefundAsync(
        RecordWebhookRefundFailureParameters parameters,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var found = await scope.ExecuteWithContextAsync<(Guid?, Guid?)>(async db =>
        {
            var payments = db.Payments.AsNoTracking().Where(p => p.PaymentProviderAlias == parameters.ProviderAlias);
            if (!string.IsNullOrWhiteSpace(parameters.OriginalTransactionId) &&
                await payments.FirstOrDefaultAsync(
                    p => p.PaymentType == PaymentType.Payment && p.TransactionId == parameters.OriginalTransactionId,
                    cancellationToken) is { } original)
            {
                return (original.Id, original.InvoiceId);
            }

            return await payments.FirstOrDefaultAsync(
                p => (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) &&
                     p.TransactionId == parameters.RefundTransactionId,
                cancellationToken) is { } refund
                ? (refund.ParentPaymentId, refund.InvoiceId)
                : (null, null);
        });
        scope.Complete();
        return found;
    }

    /// <summary>
    /// Changes the refund that the event is about. The gateway's ID decides which one that is. The amount alone decides only
    /// when no other refund can be meant, because gateways also send an event for a refund that they refused at once. In
    /// doubt the refund keeps counting as made, and staff answer.
    /// </summary>
    /// <returns>The refunds that counted as paid out until now.</returns>
    private async Task<List<Payment>> ApplyRefundFailureAsync(
        MerchelloDbContext db,
        Invoice invoice,
        Guid? originalPaymentId,
        RecordWebhookRefundFailureParameters parameters,
        CrudResult<Payment?> result,
        CancellationToken cancellationToken)
    {
        var refunds = await db.Payments
            .Where(p => p.InvoiceId == invoice.Id &&
                        p.PaymentProviderAlias == parameters.ProviderAlias &&
                        (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
            .ToListAsync(cancellationToken);
        var reference = parameters.RefundTransactionId;
        if (refunds.FirstOrDefault(r => r.TransactionId == reference) is { } refund)
        {
            result.ResultObject = refund;
            return parameters.IsOutcomeUnknown ? QuestionRefunds(invoice, [refund], parameters, result) : FailRefund(invoice, refund, parameters, result);
        }

        if (RefundAttempts.GetAll(invoice).Any(a =>
                a.GatewayReference == reference &&
                (a.State == RefundAttemptState.Refused ||
                 a is { State: RefundAttemptState.ReportedEvent, IsReportedMade: false } && (parameters.IsOutcomeUnknown || !a.IsUnknown))))
        {
            result.AddWarningMessage("Refund failure already recorded.");
            return [];
        }

        // One refund can span several gateway refunds, whose IDs are stored together
        if (refunds.FirstOrDefault(r => MatchesRefundTransactionId(r.TransactionId, reference)) is { } splitRefund)
        {
            result.ResultObject = splitRefund;
            return parameters.IsOutcomeUnknown
                ? QuestionRefunds(invoice, [splitRefund], parameters, result)
                : await FailPartAsync(db, invoice, splitRefund, parameters, result, cancellationToken);
        }

        var amount = parameters.Amount is { } reported ? _currencyService.Round(reported, invoice.CurrencyCode) : (decimal?)null;
        var attempts = RefundAttempts.GetAll(invoice).Where(a => a.PaymentId == originalPaymentId).ToList();
        var open = attempts.Where(a => a.State == RefundAttemptState.Open).ToList();
        var possible = open.Where(a => a.GatewayReference == null && a.Amount == amount).ToList();
        if (open.FirstOrDefault(a => a.GatewayReference == reference && !RefundAttempts.IsBeingSent(a, DateTime.UtcNow)) is { } sameRefund)
        {
            return CloseOpenRefund(invoice, sameRefund, parameters, result);
        }

        if (open.Any(a => RefundAttempts.IsBeingSent(a, DateTime.UtcNow)))
        {
            // As an error, the gateway sends the event again when the refund is on record
            result.AddErrorMessage("The refund is not recorded yet.");
            return [];
        }

        var recorded = refunds
            .Where(r => r.PaymentSuccess &&
                        r.ParentPaymentId == originalPaymentId &&
                        Math.Abs(r.Amount) == amount &&
                        (RefundTransactionIds.IsMadeUp(r.TransactionId) ||
                         attempts.Any(a => a.RefundId == r.Id && RefundAttempts.IsRecordedWithoutReference(a))))
            .ToList();
        var ended = attempts
            .Where(a => a.State is RefundAttemptState.Refused or RefundAttemptState.StatedNotMade && a.GatewayReference == null && a.Amount == amount)
            .ToList();
        switch (parameters.IsOutcomeUnknown, recorded, possible)
        {
            case (false, [var only], []) when ended.Count == 0:
                // With the ID, the same event does nothing the next time
                only.TransactionId = reference;
                result.ResultObject = only;
                return FailRefund(invoice, only, parameters, result);

            case (false, [], [var only]) when ended.Count == 0:
                return CloseOpenRefund(invoice, only, parameters, result);

            case (true, [], [_, ..]):
                // Staff have the question already
                result.AddWarningMessage("The refund got no clear answer before.");
                return [];

            case (false, [], []) when ended is [var only]:
                // It counts no more already. Now its ID is known, and the gateway confirms what staff may have stated.
                RefundAttempts.Save(invoice, only with { State = RefundAttemptState.Refused, GatewayReference = reference });
                result.AddWarningMessage("Refund failure already recorded.");
                return [];

            case (false, [], []) when ended.Count > 0:
                SaveReport(invoice, originalPaymentId, parameters);
                result.AddWarningMessage("Refund failure already recorded.");
                return [];

            case (_, [], []):
                logger.LogError(
                    "{Provider} reported that refund {RefundTx} of payment {OriginalTx} on invoice {InvoiceId} failed, but it is not on record.",
                    parameters.ProviderAlias, reference, parameters.OriginalTransactionId, invoice.Id);
                result.AddWarningMessage("Failed refund was never recorded.");
                SaveReport(invoice, originalPaymentId, parameters);
                if (open.Count > 0 || refunds.Any(r => r.PaymentSuccess))
                {
                    AddStaffNote(
                        invoice,
                        $"A refund that could not be matched to one on this order {DescribeEvent(parameters)}. Check {parameters.ProviderAlias} for the amount the customer is still owed.");
                }

                return [];

            default:
                return QuestionRefunds(invoice, recorded, parameters, result);
        }
    }

    private List<Payment> FailRefund(Invoice invoice, Payment refund, RecordWebhookRefundFailureParameters parameters, CrudResult<Payment?> result)
    {
        // The gateway has decided, so nobody has to answer, and a statement of staff needs no check any more
        if (RefundAttempts.FindOf(invoice, refund.Id) is { } attempt)
        {
            RefundAttempts.Remove(invoice, attempt.Id);
        }

        if (!refund.PaymentSuccess)
        {
            result.AddWarningMessage("Refund failure already recorded.");
            return [];
        }

        RefundAttempts.MarkNotMade(refund);
        AddStaffNote(
            invoice,
            $"Refund of {FormatRefund(refund)} {DescribeEvent(parameters)}. The customer has not been refunded; reissue the refund.");
        return [refund];
    }

    private List<Payment> CloseOpenRefund(
        Invoice invoice,
        RefundAttempt attempt,
        RecordWebhookRefundFailureParameters parameters,
        CrudResult<Payment?> result)
    {
        result.AddWarningMessage("The refund had no clear answer before.");
        if (parameters.IsOutcomeUnknown)
        {
            return [];
        }

        RefundAttempts.Save(invoice, attempt with { State = RefundAttemptState.Refused, GatewayReference = parameters.RefundTransactionId });
        AddStaffNote(
            invoice,
            $"The refund of {_currencyService.FormatAmount(attempt.Amount, invoice.CurrencyCode)} that {parameters.ProviderAlias} had given no clear answer to {DescribeEvent(parameters)}. The customer has not been refunded; refund it again.");
        return [];
    }

    /// <summary>
    /// The refunds keep counting as made, and staff have to answer before anything else is refunded.
    /// </summary>
    private List<Payment> QuestionRefunds(
        Invoice invoice,
        IReadOnlyCollection<Payment> refunds,
        RecordWebhookRefundFailureParameters parameters,
        CrudResult<Payment?> result,
        string? advice = null)
    {
        var reference = parameters.RefundTransactionId;
        var isToldBefore = string.IsNullOrWhiteSpace(parameters.WebhookEventId) &&
            RefundAttempts.FindReport(invoice, reference) is { IsReportedMade: false } before && before.IsUnknown == parameters.IsOutcomeUnknown;
        if (refunds.Any(r => !r.PaymentSuccess) || isToldBefore)
        {
            result.AddWarningMessage("Refund failure already recorded.");
            return [];
        }

        foreach (var refund in refunds)
        {
            RefundAttempts.Question(invoice, refund);
        }

        SaveReport(invoice, refunds.FirstOrDefault()?.ParentPaymentId, parameters);
        logger.LogWarning(
            "It is not clear what became of a refund on invoice {InvoiceId}: {Provider} reported {RefundTx} ({Reason}). Staff have to answer.",
            invoice.Id, parameters.ProviderAlias, reference, parameters.Reason);
        result.AddWarningMessage("Staff have to check the refund.");
        AddStaffNote(
            invoice,
            (parameters.IsOutcomeUnknown
                ? $"The refund of {FormatRefund(refunds.First())} was accepted, but {DescribeEvent(parameters)}, so it is not certain that the customer got the money."
                : advice ?? $"A refund of {_currencyService.FormatAmount(parameters.Amount ?? 0m, invoice.CurrencyCode)} {DescribeEvent(parameters)}, and more than one refund of this order can be meant.") +
            $" It still counts as refunded. Check {parameters.ProviderAlias}, and record the answer in the refund window before you refund anything else.");
        return [];
    }

    /// <summary>
    /// One of the gateway refunds that a recorded refund was divided into has failed. That part gets a record of its own,
    /// so its amount can be refunded again.
    /// </summary>
    private async Task<List<Payment>> FailPartAsync(
        MerchelloDbContext db,
        Invoice invoice,
        Payment refund,
        RecordWebhookRefundFailureParameters parameters,
        CrudResult<Payment?> result,
        CancellationToken cancellationToken)
    {
        var reference = parameters.RefundTransactionId;
        var otherParts = (refund.TransactionId ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => id != reference)
            .ToList();
        var othersFailed = otherParts.All(id => RefundAttempts.GetAll(invoice).Any(a =>
            a is { State: RefundAttemptState.ReportedEvent, IsUnknown: false, IsReportedMade: false } && a.GatewayReference == id));
        if (othersFailed)
        {
            return FailRefund(invoice, refund, parameters, result);
        }

        var total = Math.Abs(refund.Amount);
        var amount = _currencyService.Round(parameters.Amount ?? 0m, refund.CurrencyCode);
        if (!refund.PaymentSuccess || amount <= 0m || amount >= total)
        {
            return QuestionRefunds(
                invoice,
                [refund],
                parameters,
                result,
                $"Part of the {FormatRefund(refund)} refund {DescribeEvent(parameters)}, and {parameters.ProviderAlias} did not say how much. If only part of it reached the customer, answer that it was not made, and record that part as a manual refund.");
        }

        var original = await db.Payments.FirstAsync(p => p.Id == refund.ParentPaymentId, cancellationToken);
        var failed = paymentFactory.CreateRefund(
            originalPayment: original,
            refundAmount: amount,
            reason: refund.RefundReason ?? string.Empty,
            transactionId: reference,
            currencyCode: refund.CurrencyCode,
            storeCurrencyCode: invoice.StoreCurrencyCode,
            pricingExchangeRate: invoice.PricingExchangeRate,
            isPartialRefund: true);
        RefundAttempts.MarkNotMade(failed);
        failed.DateCreated = refund.DateCreated;
        if (refund.AmountInStoreCurrency is { } inStoreCurrency)
        {
            failed.AmountInStoreCurrency = _currencyService.Round(inStoreCurrency * amount / total, invoice.StoreCurrencyCode);
            refund.AmountInStoreCurrency = inStoreCurrency - failed.AmountInStoreCurrency;
        }

        RefundedMoney.Divide(refund, failed);
        refund.Amount += amount;
        refund.PaymentType = PaymentType.PartialRefund;
        refund.TransactionId = string.Join(',', otherParts);
        FailedRefundTaxReturn.AddFailedPart(invoice.ExtendedData, refund.Id, failed.Id);
        if (RefundAttempts.FindOf(invoice, refund.Id) is { } attempt)
        {
            RefundAttempts.Save(invoice, attempt with { Amount = total - amount });
        }

        db.Payments.Add(failed);
        result.ResultObject = failed;
        AddStaffNote(
            invoice,
            $"{FormatRefund(failed)} of the refund of {_currencyService.FormatAmount(total, refund.CurrencyCode)} {DescribeEvent(parameters)}. The customer has not got that part; refund it again. The other {FormatRefund(refund)} still counts as refunded.");
        return [failed];
    }

    private static void SaveReport(Invoice invoice, Guid? paymentId, RecordWebhookRefundFailureParameters parameters) =>
        RefundAttempts.SaveReport(
            invoice,
            CreateReport(paymentId, parameters.RefundTransactionId, parameters.Amount) with { IsUnknown = parameters.IsOutcomeUnknown },
            parameters.WebhookEventId);

    private static RefundAttempt CreateReport(Guid? paymentId, string reference, decimal? amount)
    {
        var nowUtc = DateTime.UtcNow;
        return new RefundAttempt
        {
            Id = GuidExtensions.NewSequentialGuid,
            PaymentId = paymentId ?? Guid.Empty,
            Key = $"event-{reference}",
            Amount = amount ?? 0m,
            StartedUtc = nowUtc,
            SentUtc = nowUtc,
            State = RefundAttemptState.ReportedEvent,
            GatewayReference = reference
        };
    }

    /// <summary>
    /// The gateway reports a refund as made, and more than one refund can be meant. Those count as refunded already, so
    /// nothing changes until staff have looked.
    /// </summary>
    private async Task AskWhichRefundWasMadeAsync(
        MerchelloDbContext db,
        Invoice invoice,
        Payment originalPayment,
        RefundReportMatch match,
        RecordWebhookRefundParameters parameters,
        decimal amount,
        CancellationToken cancellationToken)
    {
        var reference = GetReportReference(parameters);
        if (reference != null)
        {
            var isToldBefore = RefundAttempts.FindReport(invoice, reference) is { IsReportedMade: true };
            RefundAttempts.SaveReport(invoice, CreateReport(originalPayment.Id, reference, amount) with { IsReportedMade = true }, parameters.WebhookEventId);
            if (isToldBefore)
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
        }

        var recordedIds = match.Possible.Select(a => a.RefundId).OfType<Guid>().ToList();
        foreach (var refund in await db.Payments.Where(p => recordedIds.Contains(p.Id) && p.PaymentSuccess).ToListAsync(cancellationToken))
        {
            RefundAttempts.Question(invoice, refund);
        }

        AddStaffNote(
            invoice,
            $"{parameters.ProviderAlias} reported that a refund of {_currencyService.FormatAmount(amount, originalPayment.CurrencyCode)} was made ({reference ?? "no ID"}). It could not be matched, because more than one refund of this order can be meant. Everything that may have been refunded still counts as refunded. Check {parameters.ProviderAlias}, and record the answer in the refund window before you refund anything else.");
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The gateway reports a refund as made that is on record. It can be a refund that failed before: some gateways can
    /// still correct that.
    /// </summary>
    /// <returns>The refund when it counts as refunded again, otherwise null.</returns>
    private async Task<Payment?> ConfirmRecordedRefundAsync(
        MerchelloDbContext db,
        Guid refundId,
        RecordWebhookRefundParameters parameters,
        CancellationToken cancellationToken)
    {
        var refund = await db.Payments.FirstAsync(p => p.Id == refundId, cancellationToken);
        if (refund.TransactionId != parameters.RefundTransactionId ||
            await db.Invoices.FirstOrDefaultAsync(i => i.Id == refund.InvoiceId, cancellationToken) is not { } invoice)
        {
            return null;
        }

        if (RefundAttempts.IsKnownEvent(invoice, parameters.RefundTransactionId, parameters.WebhookEventId))
        {
            return null;
        }

        var attempt = RefundAttempts.FindOf(invoice, refund.Id);
        if (refund.PaymentSuccess)
        {
            // An event that comes twice is recognised by its ID, also after the refund has failed
            if (refund.WebhookEventId != null && refund.WebhookEventId != parameters.WebhookEventId)
            {
                SaveMadeReport(invoice, refund, parameters);
            }

            refund.WebhookEventId ??= parameters.WebhookEventId;
            if (attempt is { State: RefundAttemptState.Questioned })
            {
                RefundAttempts.MarkMade(invoice, attempt, refund);
                NoteConfirmed(invoice, refund, parameters.ProviderAlias);
            }

            await db.SaveChangesAsync(cancellationToken);
            return null;
        }

        // A total says nothing about this one refund
        if (parameters.IsCumulativeAmount)
        {
            return null;
        }

        refund.PaymentSuccess = true;
        refund.CaptureStatus = PaymentCaptureStatus.Captured;
        FailedRefundTaxReturn.MadeAfterAll(invoice.ExtendedData, refund.Id);
        SaveMadeReport(invoice, refund, parameters);
        if (attempt != null)
        {
            RefundAttempts.MarkMade(invoice, attempt, refund);
        }

        NoteMadeAfterAll(invoice, refund, parameters.ProviderAlias);
        await db.SaveChangesAsync(cancellationToken);
        return refund;
    }

    private static void SaveMadeReport(Invoice invoice, Payment refund, RecordWebhookRefundParameters parameters)
    {
        if (!string.IsNullOrWhiteSpace(parameters.WebhookEventId))
        {
            RefundAttempts.SaveReport(
                invoice,
                CreateReport(refund.ParentPaymentId, parameters.RefundTransactionId, Math.Abs(refund.Amount)) with { IsReportedMade = true },
                parameters.WebhookEventId);
        }
    }

    /// <summary>
    /// The gateway reported this refund as failed, staff were asked, and now it is reported as made. That can be an older
    /// event that comes late, and most gateways do not say when an event happened. So staff still have to answer, and the
    /// failure stays what the gateway reported last.
    /// </summary>
    private void KeepQuestion(Invoice invoice, Payment refund, RecordWebhookRefundParameters parameters)
    {
        if (RefundAttempts.FindReport(invoice, parameters.RefundTransactionId) is { } failure)
        {
            RefundAttempts.SaveReport(invoice, failure, parameters.WebhookEventId);
        }

        var note = $"{parameters.ProviderAlias} now says that the refund of {FormatRefund(refund)} ({parameters.RefundTransactionId}), which had failed, was made after all. That can be an older message that came late, so it still has to be checked. Check {parameters.ProviderAlias}, and record the answer in the refund window.";
        if (invoice.Notes.All(n => n.Description != note))
        {
            AddStaffNote(invoice, note);
        }
    }

    private void NoteConfirmed(Invoice invoice, Payment refund, string providerAlias) =>
        AddStaffNote(invoice, $"{providerAlias} confirmed the refund of {FormatRefund(refund)} ({refund.TransactionId}). Nobody has to check it any more.");

    private static string? GetReportReference(RecordWebhookRefundParameters parameters) =>
        !string.IsNullOrWhiteSpace(parameters.RefundTransactionId) ? parameters.RefundTransactionId : parameters.WebhookEventId;

    /// <summary>
    /// The key, unless a payment or refund has it already: a key is unique. The refund is more important than its key.
    /// </summary>
    private static async Task<string?> GetFreeKeyAsync(MerchelloDbContext db, string? key, CancellationToken cancellationToken) =>
        key != null && !await db.Payments.AnyAsync(p => p.IdempotencyKey == key, cancellationToken) ? key : null;

    /// <summary>
    /// A refund that counted as not made was made after all, and is on record now.
    /// </summary>
    private void NoteMadeAfterAll(Invoice invoice, Payment refund, string providerAlias) =>
        AddStaffNote(
            invoice,
            $"{providerAlias} now says that the refund of {FormatRefund(refund)} ({refund.TransactionId}), which had failed or was recorded as not made, was made after all. It counts as refunded again. That can be an older message that came late, and you may have refunded the customer in another way since then, so check {providerAlias}.");

    /// <summary>
    /// Refuses a request whose key belongs to a refund that failed, or to one of another amount.
    /// </summary>
    private bool TryRefuseRepeat(CrudResult<Payment> result, Payment refund, decimal? requestedAmount)
    {
        if (!refund.PaymentSuccess)
        {
            ReportFailedRefund(result, refund);
            return true;
        }

        if (requestedAmount is not { } amount || _currencyService.Round(amount, refund.CurrencyCode) == Math.Abs(refund.Amount))
        {
            return false;
        }

        result.AddErrorMessage(
            $"This idempotency key belongs to another refund, of {FormatRefund(refund)}. Refund it as a new refund, with another idempotency key.");
        return true;
    }

    /// <summary>
    /// Answers a request for a refund that was made before and failed afterwards.
    /// </summary>
    private void ReportFailedRefund(CrudResult<Payment> result, Payment refund)
    {
        result.ResultObject = null;
        result.AddErrorMessage(
            $"This refund of {FormatRefund(refund)} was sent before and has failed: the customer did not get the money. Refund it as a new refund, with another idempotency key.");
    }

    private string FormatRefund(Payment refund) => _currencyService.FormatAmount(Math.Abs(refund.Amount), refund.CurrencyCode);

    private static string DescribeEvent(RecordWebhookRefundFailureParameters parameters) =>
        $"{(parameters.IsOutcomeUnknown ? "got no clear result" : "failed")} at {parameters.ProviderAlias} ({parameters.RefundTransactionId}): {parameters.Reason ?? "no reason given"}";

    private static void AddStaffNote(Invoice invoice, string description)
    {
        var nowUtc = DateTime.UtcNow;
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = nowUtc,
            Author = "System",
            VisibleToCustomer = false,
            Description = description
        });
        invoice.DateUpdated = nowUtc;
    }

    private async Task PublishRefundFailedAsync(Payment refund, string? reason)
    {
        try
        {
            await HydratePaymentInvoiceAsync(refund, CancellationToken.None);
            var scopeTarget = await storeContext.ResolveStoreScopeTargetAsync(refund.Invoice?.StoreId, multiStoreService, CancellationToken.None);
            using var storeScope = storeContext.BeginResolvedStoreScope(scopeTarget);
            await notificationPublisher.PublishAsync(new PaymentRefundFailedNotification(refund, reason), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during post-commit work for failed refund {RefundId}. The refund stays recorded as failed.", refund.Id);
        }
    }
}
