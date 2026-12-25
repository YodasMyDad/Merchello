using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <inheritdoc />
public class UnconfirmedRefundService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    ILogger<UnconfirmedRefundService> logger,
    IMerchelloNotificationPublisher notificationPublisher,
    IRefundAuthorizationService? refundAuthorizationService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IUnconfirmedRefundService
{
    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetPaymentsToAnswerAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken));
        scope.Complete();
        return RefundAttempts.GetUnanswered(invoice).Select(a => a.PaymentId).ToHashSet();
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment?>> ResolveAsync(ResolveUnconfirmedRefundParameters parameters, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment?>();
        Payment? payment;
        List<Return> returnsInProgress = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            payment = await scope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.Payments
                    .AsNoTracking()
                    .Include(p => p.Invoice)
                    .FirstOrDefaultAsync(p => p.Id == parameters.PaymentId, cancellationToken);
                if (found != null)
                {
                    returnsInProgress = await RefundAttemptLedger.FindReturnsInProgressAsync(db, found.InvoiceId, cancellationToken);
                }

                return found;
            });
            scope.Complete();
        }

        // Refunds of the other payments of the order are shown as well, but each is answered for its own payment
        if (RefundAttempts.GetUnanswered(payment?.Invoice).FirstOrDefault(a => a.Id == parameters.RefundId && a.PaymentId == parameters.PaymentId) is not { } attempt)
        {
            result.AddErrorMessage(OldWindow);
            return result;
        }

        if (RefundAttempts.IsBeingSent(attempt, DateTime.UtcNow))
        {
            result.AddErrorMessage("This refund is being sent now. Wait two minutes, then reload the order.");
            return result;
        }

        if (RefundAttemptLedger.FindReturn(returnsInProgress, attempt) is { } itsReturn)
        {
            result.AddErrorMessage($"This refund belongs to return {itsReturn.RmaNumber}. Record the answer on the return.");
            return result;
        }

        if (parameters.Action == UnconfirmedRefundAction.TreatAsNotRefunded &&
            RefundAttemptLedger.GetNotMadeRefusal(attempt, parameters.AuthorizingUser, refundAuthorizationService) is { } refusal)
        {
            result.AddErrorMessage(refusal);
            return result;
        }

        var performedBy = parameters.AuthorizingUser?.Name;
        var ledger = new RefundAttemptLedger(efCoreScopeProvider, logger);
        if (attempt.State == RefundAttemptState.Questioned)
        {
            await AnswerQuestionedAsync();
            return result;
        }

        switch (parameters.Action)
        {
            case UnconfirmedRefundAction.SendAgain:
                Copy(await paymentService.ProcessRefundAsync(
                    new ProcessRefundParameters
                    {
                        PaymentId = attempt.PaymentId,
                        Amount = attempt.Amount,
                        Reason = attempt.Reason ?? DefaultReason,
                        IdempotencyKey = attempt.Key,
                        AuthorizingUser = parameters.AuthorizingUser
                    },
                    cancellationToken));
                break;
            case UnconfirmedRefundAction.RecordAsRefunded:
                Copy(await paymentService.RecordManualRefundAsync(
                    new RecordManualRefundParameters
                    {
                        PaymentId = attempt.PaymentId,
                        Amount = attempt.Amount,
                        Reason = attempt.Reason ?? DefaultReason,
                        IdempotencyKey = attempt.Key,
                        AuthorizingUser = parameters.AuthorizingUser
                    },
                    cancellationToken));
                break;
            case UnconfirmedRefundAction.TreatAsNotRefunded:
                logger.LogWarning(
                    "{PerformedBy} stated that a refund of {Amount} for payment {PaymentId} was not made at the gateway",
                    performedBy, attempt.Amount, attempt.PaymentId);
                await ledger.CloseAsNotMadeAsync(payment!.InvoiceId, [attempt.Key], performedBy);
                break;
            default:
                result.AddErrorMessage(ChooseAnswer);
                break;
        }

        return result;

        async Task AnswerQuestionedAsync()
        {
            if (parameters.Action is not (UnconfirmedRefundAction.RecordAsRefunded or UnconfirmedRefundAction.TreatAsNotRefunded))
            {
                result.AddErrorMessage(parameters.Action == UnconfirmedRefundAction.SendAgain
                    ? "This refund cannot be sent again. Check at the payment gateway whether it was made."
                    : ChooseAnswer);
                return;
            }

            var wasMade = parameters.Action == UnconfirmedRefundAction.RecordAsRefunded;
            var (isAnswered, notMade) = (false, (Payment?)null);
            await InvoicePaymentLocks.ExecuteLockedAsync(
                payment!.InvoiceId,
                async () => (isAnswered, notMade) = await ledger.AnswerQuestionedAsync(payment.InvoiceId, attempt.Id, wasMade, performedBy),
                cancellationToken);
            if (!isAnswered)
            {
                result.AddErrorMessage(OldWindow);
            }
            else if (notMade != null)
            {
                logger.LogWarning(
                    "{PerformedBy} stated that recorded refund {RefundId} of payment {PaymentId} was not made at the gateway",
                    performedBy, notMade.Id, attempt.PaymentId);
                await PublishFailedAsync(notMade);
            }
        }

        void Copy(CrudResult<Payment> outcome)
        {
            result.ResultObject = outcome.ResultObject;
            result.Messages.AddRange(outcome.Messages);
        }
    }

    private async Task PublishFailedAsync(Payment refund)
    {
        try
        {
            var scopeTarget = await storeContext.ResolveStoreScopeTargetAsync(refund.Invoice?.StoreId, multiStoreService, CancellationToken.None);
            using var storeScope = storeContext.BeginResolvedStoreScope(scopeTarget);
            await notificationPublisher.PublishAsync(new PaymentRefundFailedNotification(refund, "Staff stated that it was not made"), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during post-commit work for refund {RefundId}, which staff stated was not made.", refund.Id);
        }
    }

    private const string OldWindow = "This refund is not waiting for an answer any more. Reload the order and check its refunds.";

    private const string ChooseAnswer = "Choose what happened to this refund.";

    private const string DefaultReason = "Refund without a clear answer from the payment gateway";
}
