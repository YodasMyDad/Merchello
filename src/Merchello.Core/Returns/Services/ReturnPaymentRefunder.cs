using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Returns.Services;

/// <summary>
/// Divides the refund of a return over the payments of its order, and sends the refunds.
/// </summary>
internal sealed class ReturnPaymentRefunder(IPaymentService paymentService, ICurrencyService currencyService, ILogger logger)
{
    /// <summary>
    /// Adds the refunds that are still needed to reach the amount of the plan.
    /// </summary>
    /// <param name="returnId">The return.</param>
    /// <param name="plan">The plan to complete.</param>
    /// <param name="payments">The payments of the invoice.</param>
    /// <param name="unconfirmedElsewhere">What other returns may have refunded already, by payment.</param>
    /// <param name="parameters">What staff asked for.</param>
    /// <param name="firstNumber">The lowest number that a refund of this return may still use.</param>
    /// <param name="cancellationToken">Cancels the look-up: nothing is sent here.</param>
    /// <returns>Why it is not possible, or null.</returns>
    public async Task<string?> AddMissingRefundsAsync(
        Guid returnId,
        ReturnRefundPlan plan,
        IEnumerable<Payment> payments,
        IReadOnlyDictionary<Guid, decimal> unconfirmedElsewhere,
        ProcessReturnRefundParameters parameters,
        int firstNumber,
        CancellationToken cancellationToken)
    {
        var missing = plan.Amount - plan.CommittedAmount;
        if (missing <= 0m)
        {
            return null;
        }

        var (candidates, error) = await GetCandidatesAsync(
            missing,
            payments,
            plan.Unconfirmed,
            unconfirmedElsewhere,
            ReturnRefundPlans.GetKeysNotMade(returnId, plan),
            parameters,
            cancellationToken);
        if (error != null)
        {
            return error;
        }

        if (candidates.Count == 0)
        {
            return parameters.PaymentId.HasValue
                ? "The specified payment was not found or cannot be refunded for this invoice."
                : "No refundable captured payment was found for this invoice.";
        }

        if (ReturnRefundCandidate.Divide(missing, candidates) is not { } parts)
        {
            var available = candidates.Sum(c => c.Available);
            return missing > available
                ? parameters.PaymentId.HasValue
                    ? $"Return refund amount ({Format(missing, candidates[0].Payment)}) exceeds the payment's remaining refundable amount ({Format(available, candidates[0].Payment)})."
                    : $"Return refund amount ({Format(missing, candidates[0].Payment)}) exceeds what the payments of this invoice can still refund ({Format(available, candidates[0].Payment)})."
                : $"{Format(missing, candidates[0].Payment)} cannot be refunded, because a payment method of this order only allows a refund of the whole payment. Change the amount, or record a manual refund.";
        }

        var number = Math.Max(firstNumber, plan.Parts.Select(p => p.Number + 1).DefaultIfEmpty(1).Max());
        foreach (var (candidate, amount) in parts)
        {
            plan.Parts.Add(new ReturnRefundPart
            {
                Number = number++,
                PaymentId = candidate.Payment.Id,
                Amount = amount,
                IsManual = candidate.IsManual,
                Status = ReturnRefundPartStatus.Unconfirmed,
                SentUtc = DateTime.UtcNow
            });
        }

        return null;
    }

    /// <summary>
    /// The refund that an older version left behind, now that staff saw it at the gateway. That version saved neither its
    /// payment nor its amount, only that it was always one refund.
    /// </summary>
    /// <param name="amount">The amount that staff saw.</param>
    /// <param name="since">When the refund can have been sent at the earliest.</param>
    /// <param name="payments">The payments of the invoice.</param>
    /// <param name="refundsElsewhere">
    /// The recorded refunds that belong to no return. The gateway may have reported this one. A refund that was made from
    /// the order page, or recorded there, is another one.
    /// </param>
    /// <param name="unconfirmedElsewhere">What other returns may have refunded already, by payment.</param>
    /// <param name="parameters">What staff asked for.</param>
    /// <param name="cancellationToken">Cancels the look-up: nothing is sent here.</param>
    /// <returns>The refund, or why it cannot be recorded.</returns>
    public async Task<(ReturnRefundPart? Refund, string? Error)> FindLeftoverRefundAsync(
        decimal amount,
        DateTime since,
        IEnumerable<Payment> payments,
        IEnumerable<Payment> refundsElsewhere,
        IReadOnlyDictionary<Guid, decimal> unconfirmedElsewhere,
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken)
    {
        var reported = refundsElsewhere
            .Where(r => r.ParentPaymentId.HasValue &&
                        !string.IsNullOrEmpty(r.WebhookEventId) &&
                        string.IsNullOrEmpty(r.IdempotencyKey) &&
                        Math.Abs(r.Amount) == amount &&
                        (parameters.PaymentId ?? r.ParentPaymentId) == r.ParentPaymentId)
            .OrderBy(r => r.DateCreated)
            .FirstOrDefault();
        if (reported != null)
        {
            return (new ReturnRefundPart
            {
                Number = 1,
                PaymentId = reported.ParentPaymentId!.Value,
                Amount = amount,
                Status = ReturnRefundPartStatus.Refunded,
                RefundPaymentId = reported.Id,
                SentUtc = since
            }, null);
        }

        var (candidates, error) = await GetCandidatesAsync(amount, payments, [], unconfirmedElsewhere, [], parameters, cancellationToken);
        if (error != null)
        {
            return (null, error);
        }

        // Staff saw it at a gateway, so a payment without one is only possible when the order has no other
        var hasGateway = candidates.Any(c => !c.IsManual);
        var possible = candidates
            .Where(c => c.IsManual != hasGateway && (c.Available == amount || (c.Available > amount && c.AllowsPartialRefund)))
            .ToList();
        return possible is [var candidate]
            ? (new ReturnRefundPart { Number = 1, PaymentId = candidate.Payment.Id, Amount = amount, SentUtc = since }, null)
            : (null, possible.Count == 0
                ? "No payment of this order fits a refund of this amount. Set the refund amount to what the payment gateway shows, and choose the payment that was refunded."
                : "More than one payment can have been refunded. Choose the payment for which the payment gateway shows the refund.");
    }

    /// <summary>
    /// The payments that can still be refunded, or why that is unknown.
    /// </summary>
    private async Task<(List<ReturnRefundCandidate> Candidates, string? Error)> GetCandidatesAsync(
        decimal amount,
        IEnumerable<Payment> payments,
        IEnumerable<ReturnRefundPart> unconfirmed,
        IReadOnlyDictionary<Guid, decimal> unconfirmedElsewhere,
        IReadOnlyCollection<string> refundKeysNotMade,
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken)
    {
        List<ReturnRefundCandidate> candidates = [];
        foreach (var payment in payments.Where(p => p is { PaymentType: PaymentType.Payment, PaymentSuccess: true, CaptureStatus: PaymentCaptureStatus.Captured }))
        {
            if (parameters.PaymentId.HasValue && payment.Id != parameters.PaymentId.Value)
            {
                continue;
            }

            var remaining = payment.GetRemainingRefundableAmount(currencyService);
            if (remaining <= 0m)
            {
                continue;
            }

            var previewResult = await paymentService.PreviewRefundAsync(
                new PreviewRefundParameters { PaymentId = payment.Id, Amount = amount, RefundKeysNotMade = refundKeysNotMade },
                cancellationToken);
            if (previewResult.ResultObject is not { } preview)
            {
                return ([], previewResult.Messages.FirstOrDefault()?.Message ?? "Unable to preview refund for the selected payment.");
            }

            var available = Math.Min(
                preview.RefundableAmount,
                remaining - unconfirmed.Where(p => p.PaymentId == payment.Id).Sum(p => p.Amount) - unconfirmedElsewhere.GetValueOrDefault(payment.Id));
            var isManual = parameters.IsManualRefund ||
                           string.IsNullOrWhiteSpace(payment.PaymentProviderAlias) ||
                           string.Equals(payment.PaymentProviderAlias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) ||
                           !preview.SupportsRefund;
            var allowsPartialRefund = isManual || preview.SupportsPartialRefund;
            if (available > 0m && (allowsPartialRefund || available == remaining))
            {
                candidates.Add(new ReturnRefundCandidate(payment, available, isManual, allowsPartialRefund));
            }
        }

        return (candidates, null);
    }

    /// <summary>
    /// Sends every unconfirmed refund of the plan. One that fails does not stop the others.
    /// </summary>
    /// <param name="returnId">The return.</param>
    /// <param name="plan">The plan, already saved on the return.</param>
    /// <param name="recordOnly">The refunds that staff saw at the gateway: these are only recorded.</param>
    /// <param name="reason">The reason to record for a refund that has none of its own.</param>
    /// <param name="authorizingUser">The user whose refund limit still has to be checked, if any.</param>
    /// <param name="startedBy">The user who asked for the refunds, if any.</param>
    /// <returns>The refunds that failed, by number.</returns>
    public async Task<Dictionary<int, (string Message, bool IsOutcomeUnknown)>> SendAsync(
        Guid returnId,
        ReturnRefundPlan plan,
        IReadOnlySet<int> recordOnly,
        string reason,
        IUser? authorizingUser,
        Guid? startedBy)
    {
        Dictionary<int, (string, bool)> failures = [];
        foreach (var part in plan.Unconfirmed.OrderBy(p => p.Number).ToList())
        {
            var key = ReturnRefundPlans.GetIdempotencyKey(returnId, part.Number);
            var isRecord = part.IsManual || recordOnly.Contains(part.Number);
            var partReason = part.Reason ?? reason;
            try
            {
                // Money moves from here on, so a request that is cancelled must not stop it half way
                var refund = isRecord
                    ? await paymentService.RecordManualRefundAsync(
                        new RecordManualRefundParameters
                        {
                            PaymentId = part.PaymentId,
                            Amount = part.Amount,
                            Reason = partReason,
                            IdempotencyKey = key,
                            AuthorizingUser = authorizingUser
                        },
                        CancellationToken.None)
                    : await paymentService.ProcessRefundAsync(
                        new ProcessRefundParameters
                        {
                            PaymentId = part.PaymentId,
                            Amount = part.Amount,
                            Reason = partReason,
                            IdempotencyKey = key,
                            AuthorizingUser = authorizingUser,
                            StartedBy = startedBy
                        },
                        CancellationToken.None);
                if (!refund.Success || refund.ResultObject == null)
                {
                    failures[part.Number] = (
                        refund.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message ?? "Refund processing failed.",
                        !isRecord && refund is not PaymentRefundResult { IsOutcomeUnknown: false });
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Refund {Number} of return {ReturnId} for payment {PaymentId} did not finish", part.Number, returnId, part.PaymentId);
                failures[part.Number] = ("Refund processing failed.", !isRecord);
            }
        }

        return failures;
    }

    private string Format(decimal amount, Payment payment) => currencyService.FormatAmount(amount, payment.CurrencyCode);
}
