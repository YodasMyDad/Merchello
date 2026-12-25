using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Saves a <see cref="RefundAttempt"/> before every refund that is sent to a gateway, while the invoice is locked in the
/// database, so the same money is not sent back twice: not by a second click, another page, another server, or after a
/// crash. See "Refund attempts" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal sealed class RefundAttemptLedger(IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider, ILogger logger)
{
    /// <summary>
    /// Decides whether this refund may be sent, and saves that it is being sent.
    /// </summary>
    /// <param name="payment">The payment to refund.</param>
    /// <param name="attempt">The refund to send.</param>
    /// <param name="supportsRefundIdempotency">Whether the gateway recognises a repeated refund by its key.</param>
    /// <param name="getRefundable">What can still be refunded of the payment, apart from the refund with this key.</param>
    /// <param name="format">Shows an amount of the payment.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal async Task<RefundClaim> StartAsync(
        Payment payment,
        RefundAttempt attempt,
        bool supportsRefundIdempotency,
        Func<MerchelloDbContext, Payment, Task<decimal>> getRefundable,
        Func<decimal, string> format,
        CancellationToken cancellationToken)
    {
        var claim = new RefundClaim();
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            claim = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, payment.InvoiceId, cancellationToken);
                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, cancellationToken);
                var current = await db.Payments
                    .AsNoTracking()
                    .Include(p => p.Invoice)
                    .Include(p => p.Refunds)
                    .FirstOrDefaultAsync(p => p.Id == payment.Id, cancellationToken);
                if (invoice == null || current == null)
                {
                    return new RefundClaim { Refusal = "The order of this payment was not found." };
                }

                // Another server can have finished the same request since this one looked
                if (await db.Payments.AnyAsync(p => p.IdempotencyKey == attempt.Key, cancellationToken))
                {
                    return new RefundClaim { IsRecorded = true };
                }

                var nowUtc = DateTime.UtcNow;
                if (RefundAttempts.FindEnded(invoice, attempt.Key) is { } ended)
                {
                    return new RefundClaim { Refusal = DescribeEnded(format(ended.Amount)) };
                }

                if (RefundAttempts.FindBlocker(invoice, attempt.Key) is { } blocker)
                {
                    return new RefundClaim { Refusal = DescribeBlocker(blocker, format) };
                }

                var before = RefundAttempts.GetOpen(invoice).FirstOrDefault(a => a.Key == attempt.Key);
                if (before == null)
                {
                    if (await getRefundable(db, current) < attempt.Amount)
                    {
                        return new RefundClaim { Refusal = "The payment was refunded in the meantime. Reload the order and check what can still be refunded." };
                    }
                }
                else if (before.PaymentId != attempt.PaymentId || before.Amount != attempt.Amount)
                {
                    return new RefundClaim
                    {
                        Refusal = $"This idempotency key belongs to another refund, of {format(before.Amount)}, that got no clear answer.",
                        IsOutcomeUnknown = true
                    };
                }
                else if (!RefundAttempts.CanSendAgain(before, supportsRefundIdempotency, nowUtc))
                {
                    return new RefundClaim
                    {
                        Refusal = RefundAttempts.IsBeingSent(before, nowUtc)
                            ? "Refund is already being processed. Please wait."
                            : DescribeUnknown(payment, format(before.Amount)),
                        IsOutcomeUnknown = true
                    };
                }

                var sent = before == null
                    ? attempt
                    : before with { SentUtc = nowUtc, IsUnknown = false };
                RefundAttempts.Save(invoice, sent);
                await db.SaveChangesAsync(cancellationToken);
                return new RefundClaim { Attempt = sent, IsRepeat = before != null };
            });
            scope.Complete();
        }, logger, $"Starting a refund for invoice {payment.InvoiceId}", cancellationToken);
        return claim;
    }

    /// <summary>
    /// Saves the end of a refund that is not on record: it was certainly not made, or nobody knows.
    /// </summary>
    /// <param name="payment">The payment to refund.</param>
    /// <param name="attempt">The refund that was sent.</param>
    /// <param name="isUnknown">Whether the money may have gone back.</param>
    /// <param name="gatewayReference">The ID that the gateway gave it all the same, or null.</param>
    /// <param name="amountText">The amount, to show to staff.</param>
    internal async Task FinishAsync(Payment payment, RefundAttempt attempt, bool isUnknown, string? gatewayReference, string amountText)
    {
        try
        {
            await UpdateAsync(payment.InvoiceId, attempt.Id, (invoice, current) =>
            {
                var ended = current with { IsUnknown = isUnknown, GatewayReference = gatewayReference ?? current.GatewayReference };
                if (!isUnknown)
                {
                    RefundAttempts.Save(invoice, ended with { State = RefundAttemptState.Refused });
                    return;
                }

                RefundAttempts.Save(invoice, ended);
                AddNote(invoice, $"{DescribeUnknown(payment, amountText)} (Transaction {payment.TransactionId}.)");
            });
        }
        catch (Exception ex)
        {
            // It stays "sent", so it still counts as refunded
            logger.LogError(ex, "Failed to save the end of a refund for invoice {InvoiceId}.", payment.InvoiceId);
        }
    }

    /// <summary>
    /// Closes open refunds, because staff checked at the gateway that they were not made.
    /// </summary>
    internal async Task CloseAsNotMadeAsync(Guid invoiceId, IReadOnlyCollection<string> keys, string? performedBy)
    {
        if (keys.Count == 0)
        {
            return;
        }

        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId);
                var closed = RefundAttempts.GetOpen(invoice).Where(a => keys.Contains(a.Key) && !RefundAttempts.IsBeingSent(a, DateTime.UtcNow)).ToList();
                if (invoice == null || closed.Count == 0)
                {
                    return false;
                }

                foreach (var attempt in closed)
                {
                    RefundAttempts.Save(invoice, attempt with { State = RefundAttemptState.StatedNotMade });
                    AddNote(invoice, DescribeAnswer(invoice, attempt, wasMade: false, performedBy));
                }

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }, logger, $"Closing refunds of invoice {invoiceId}", CancellationToken.None);
    }

    /// <summary>
    /// Closes an open refund that turned out to be on record already.
    /// </summary>
    internal Task CloseAsRecordedAsync(Guid invoiceId, Guid attemptId) =>
        UpdateAsync(invoiceId, attemptId, (invoice, attempt) => RefundAttempts.Remove(invoice, attempt.Id));

    /// <summary>
    /// Saves what staff answered about a refund that is on record already.
    /// </summary>
    /// <returns>Whether the question was still open, and the refund when it counts no more.</returns>
    internal async Task<(bool IsAnswered, Payment? NotMade)> AnswerQuestionedAsync(Guid invoiceId, Guid attemptId, bool wasMade, string? performedBy)
    {
        (bool, Payment?) answer = (false, null);
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            answer = await scope.ExecuteWriteWithContextAsync<(bool, Payment?)>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId);
                if (invoice == null ||
                    RefundAttempts.GetUnanswered(invoice).FirstOrDefault(a => a.Id == attemptId && a.State == RefundAttemptState.Questioned) is not { } attempt ||
                    await db.Payments.FirstOrDefaultAsync(p => p.Id == attempt.RefundId) is not { PaymentSuccess: true } refund)
                {
                    return (false, null);
                }

                if (wasMade)
                {
                    RefundAttempts.Confirm(invoice, attempt, refund);
                }
                else
                {
                    RefundAttempts.MarkNotMade(refund);
                    RefundAttempts.Save(invoice, attempt with { State = RefundAttemptState.StatedNotMade });
                }

                AddNote(invoice, DescribeAnswer(invoice, attempt, wasMade, performedBy));
                await db.SaveChangesAsync();
                return (true, wasMade ? null : refund);
            });
            scope.Complete();
        }, logger, $"Answering a refund of invoice {invoiceId}", CancellationToken.None);
        return answer;
    }

    /// <summary>
    /// The returns of an order that are in the middle of their refund.
    /// </summary>
    internal static Task<List<Return>> FindReturnsInProgressAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken cancellationToken) =>
        db.Returns
            .AsNoTracking()
            .Where(r => r.InvoiceId == invoiceId && r.Status == ReturnStatus.Processing)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The return that Merchello 2.14 or earlier left in the middle of its refund. That version saved nothing about it, so
    /// only the return itself shows that money may have gone back.
    /// </summary>
    internal static Return? FindLeftBehind(IEnumerable<Return> returnsInProgress) =>
        returnsInProgress.FirstOrDefault(r => !r.ExtendedData.ContainsKey(ReturnRefundPlans.ExtendedDataKey));

    /// <summary>
    /// The return that sent this refund, while that return still waits for the answer.
    /// </summary>
    internal static Return? FindReturn(IEnumerable<Return> returnsInProgress, RefundAttempt attempt) =>
        returnsInProgress.FirstOrDefault(r => attempt.State == RefundAttemptState.Open && attempt.Key.StartsWith(ReturnRefundPlans.GetIdempotencyKey(r.Id, 1), StringComparison.OrdinalIgnoreCase));

    internal static string DescribeBlocker(RefundAttempt blocker, Func<decimal, string> format) =>
        RefundAttempts.IsBeingSent(blocker, DateTime.UtcNow)
            ? $"A refund of {format(blocker.Amount)} on this order is being sent now. Wait two minutes, then reload the order."
            : $"An earlier refund of {format(blocker.Amount)} on this order got no clear answer from the payment gateway. Check there whether it was made, and record the answer in the refund window before you refund anything else.";

    internal static string DescribeReturnLeftBehind(Return leftBehind) =>
        $"A refund of return {leftBehind.RmaNumber} got no clear answer from the payment gateway. Check there whether it was made, and record the answer on the return before you refund anything else.";

    /// <summary>
    /// Why this user may not state that a refund was not made, or null. Users with a refund limit could go over it by
    /// saying so about their own refunds.
    /// </summary>
    /// <param name="attempt">The refund.</param>
    /// <param name="user">The user who answers, or null when it is not a user.</param>
    /// <param name="authorization">Knows the limits.</param>
    internal static string? GetNotMadeRefusal(RefundAttempt attempt, IUser? user, IRefundAuthorizationService? authorization) =>
        user != null && attempt.StartedBy == user.Key && authorization?.HasRefundLimit(user) == true
            ? "You started this refund, and what you may refund is limited. Someone else who may refund payments has to state that it was not made."
            : null;

    private static string DescribeAnswer(Invoice invoice, RefundAttempt attempt, bool wasMade, string? performedBy) =>
        FormattableString.Invariant($"{(string.IsNullOrWhiteSpace(performedBy) ? "Staff" : performedBy)} stated that the refund of {attempt.Amount:0.00##} {invoice.CurrencyCode} that was sent on {attempt.StartedUtc:yyyy-MM-dd HH:mm} UTC was {(wasMade ? "made" : "not made")}.");

    private static string DescribeEnded(string amountText) =>
        $"This refund of {amountText} was sent before and was not made: the customer did not get the money. Refund it as a new refund, with another idempotency key.";

    private static string DescribeUnknown(Payment payment, string amountText) =>
        $"{payment.PaymentProviderAlias} gave no clear answer to the refund of {amountText}, so the money may have gone back. Check {payment.PaymentProviderAlias}, and record the answer in the refund window of this payment.";

    private Task UpdateAsync(Guid invoiceId, Guid attemptId, Action<Invoice, RefundAttempt> update) =>
        TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId);
                if (invoice == null || RefundAttempts.GetOpen(invoice).FirstOrDefault(a => a.Id == attemptId) is not { } attempt)
                {
                    return false;
                }

                update(invoice, attempt);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }, logger, $"Updating a refund of invoice {invoiceId}", CancellationToken.None);

    private static void AddNote(Invoice invoice, string description)
    {
        invoice.DateUpdated = DateTime.UtcNow;
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "System",
            VisibleToCustomer = false,
            Description = description
        });
    }
}
