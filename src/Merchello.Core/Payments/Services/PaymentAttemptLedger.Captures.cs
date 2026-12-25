using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Captures: the same rules as for charges. The start is saved while the invoice is locked, what is owed is worked out
/// there, and a capture without a clear answer stays unknown until the gateway says what became of it.
/// See "Captures" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal sealed partial class PaymentAttemptLedger
{
    /// <summary>Bulk capture shows this as skipped, not as failed.</summary>
    internal const string NothingToCapture = "The order has nothing left to pay, so nothing can be captured. Void the authorization instead.";

    /// <summary>
    /// After a capture was saved as sent, the gateway is asked twice, each within the time of <see cref="GatewayCallBudget"/>:
    /// for the capture itself, and for what came of it. A second click waits longer than that.
    /// </summary>
    private static readonly TimeSpan CaptureSentTimeout = TimeSpan.FromMinutes(5);

    private const string BeingCaptured = "This payment is being captured now. Wait five minutes before you try again.";
    private const string WaitingForConfirmation = "A capture of this payment is waiting for the payment provider to confirm it.";

    /// <summary>
    /// Decides what may be captured now, and saves that it is being sent. While an earlier capture is open nothing is saved:
    /// see <see cref="FollowUpCaptureAsync"/>.
    /// </summary>
    /// <param name="payment">The authorised payment.</param>
    /// <param name="parameters">What was asked for.</param>
    /// <param name="paymentCurrency">The currency of the payment.</param>
    /// <param name="calculateStatus">Works out what an invoice, with its payments, still owes.</param>
    /// <param name="currencyService">For rounding and showing amounts.</param>
    /// <param name="nothingTaken">An earlier capture that took nothing, according to the gateway. It is closed first.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal async Task<CaptureClaim> StartCaptureAsync(
        Payment payment,
        CapturePaymentParameters parameters,
        string paymentCurrency,
        Func<Invoice, PaymentStatusDetails> calculateStatus,
        ICurrencyService currencyService,
        CaptureAttempt? nothingTaken,
        CancellationToken cancellationToken)
    {
        var claim = new CaptureClaim();
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            claim = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, payment.InvoiceId, cancellationToken);
                var invoice = await db.Invoices
                    .Include(i => i.Payments)
                    .FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, cancellationToken);
                if (invoice?.Payments?.FirstOrDefault(p => p.Id == payment.Id) is not { } current)
                {
                    return new CaptureClaim { Refusal = "The order of this payment was not found." };
                }

                var isClosed = nothingTaken != null && CaptureAttempts.FindOpen(invoice, current)?.IsSameRequest(nothingTaken) == true;
                if (isClosed)
                {
                    CloseAsNothingTaken(invoice, current, nothingTaken!);
                }

                var decision = DecideCapture(invoice, current, parameters, paymentCurrency, calculateStatus, currencyService, DateTime.UtcNow);
                if (decision is { Attempt: not null, Before: null })
                {
                    CaptureAttempts.Save(invoice, decision.Attempt);
                }

                await db.SaveChangesAsync(cancellationToken);
                return isClosed && decision.Refusal != null
                    ? decision with { Refusal = $"The earlier capture did not go through. {decision.Refusal}" }
                    : decision;
            });
            scope.Complete();
        }, logger, $"Starting a capture for invoice {payment.InvoiceId}", cancellationToken);
        return claim;
    }

    /// <summary>
    /// Asks the gateway about an earlier capture without a clear answer, before anything else is captured. It is only sent
    /// again, with its own key, while the gateway has never said what it captured: every request could still be processed
    /// later, so repeating it would put off the end of the wait.
    /// </summary>
    /// <param name="provider">The payment provider.</param>
    /// <param name="payment">The authorised payment.</param>
    /// <param name="claim">The claim with the earlier capture.</param>
    /// <param name="paymentCurrency">The currency of the payment.</param>
    /// <param name="startAgain">Closes the earlier capture, which took nothing, and decides again what may be captured.</param>
    /// <returns>The outcome of the earlier capture, or null and the claim that can be sent now.</returns>
    internal async Task<(CaptureClaim Claim, PaymentCaptureResult? Result)> FollowUpCaptureAsync(
        IPaymentProvider provider,
        Payment payment,
        CaptureClaim claim,
        string paymentCurrency,
        Func<CaptureAttempt, Task<CaptureClaim>> startAgain)
    {
        var before = claim.Before!;
        var askedUtc = DateTime.UtcNow;
        var found = await LookUpCaptureAsync(provider, payment, before, paymentCurrency);
        if (found is { IsKnown: true, AmountCaptured: > 0m })
        {
            return found.IsPending && before.State == PaymentAttemptState.Pending
                ? (new CaptureClaim { Refusal = WaitingForConfirmation }, null)
                : (claim, ToResult(found, payment));
        }

        if (IsNothingTaken(found, before, askedUtc))
        {
            var next = await startAgain(before);
            return next.Before == null
                ? (next, null)
                : (claim, Unknown("The state of the earlier capture has just changed."));
        }

        if (!found.IsKnown &&
            claim.CanRepeat &&
            before is { IsLookedUp: false, State: not PaymentAttemptState.Pending } &&
            !OverriddenCapture.IsUsedBy(provider) &&
            askedUtc - before.StartedUtc < (provider as IPaymentCaptureProvider)?.CaptureKeyLifetime)
        {
            var repeat = claim.Attempt! with { State = PaymentAttemptState.Sent, SentUtc = DateTime.UtcNow };
            return await UpdateOpenCaptureAsync(payment, before, (invoice, _) => CaptureAttempts.Save(invoice, repeat))
                ? (claim with { Attempt = repeat, IsRepeat = true }, null)
                : (claim, Unknown("The state of the earlier capture has just changed."));
        }

        await KeepOpenAsync(payment, before, found.IsKnown);
        return (claim, Unknown(found.IsKnown
            ? $"The earlier capture can still be processed. {TryAgainIn(before)}"
            : $"{payment.PaymentProviderAlias} did not say whether the earlier capture went through."));
    }

    /// <summary>
    /// Captures at the gateway.
    /// </summary>
    /// <returns>
    /// The outcome, and whether the gateway said how much it has captured. An unclear outcome has
    /// <see cref="PaymentCaptureErrorCodes.OutcomeUnknown"/>.
    /// </returns>
    internal async Task<(PaymentCaptureResult Result, bool IsLookedUp)> SendCaptureAsync(IPaymentProvider provider, Payment payment, CaptureClaim claim, string paymentCurrency)
    {
        var attempt = claim.Attempt!;
        var captures = OverriddenCapture.IsUsedBy(provider) ? null : provider as IPaymentCaptureProvider;
        var request = CreateRequest(payment, attempt, paymentCurrency);
        var result = await GatewayCallBudget.RunAsync(
            async token => (captures != null
                ? await captures.CapturePaymentAsync(request, token)
                : await provider.CapturePaymentAsync(request.TransactionId, request.Amount, request.CurrencyCode, token))
                ?? Unknown("The gateway gave no answer."),
            Unknown,
            logger,
            $"Capture of payment {payment.Id}");
        // A refused repeat says nothing about the first request: the gateway may still be working on that one
        if (result.Success || (!IsUnknown(result) && !claim.IsRepeat))
        {
            return (result, false);
        }

        var found = await LookUpCaptureAsync(provider, payment, attempt, paymentCurrency);
        return (found is { IsKnown: true, AmountCaptured: > 0m }
            ? ToResult(found, payment)
            : Unknown(result.ErrorMessage ?? "The gateway gave no clear answer."), found.IsKnown);
    }

    /// <summary>
    /// Saves the outcome of a capture that did not take money, or may not have. A successful one is saved with the payment.
    /// </summary>
    internal Task FinishCaptureAsync(Payment payment, CaptureClaim claim, PaymentCaptureResult result, bool isLookedUp, string amountText) =>
        UpdateCaptureAsync(payment.InvoiceId, invoice =>
        {
            var isUnknown = IsUnknown(result);
            CaptureAttempts.Save(invoice, claim.Attempt! with
            {
                State = isUnknown ? PaymentAttemptState.Unknown : PaymentAttemptState.Failed,
                IsLookedUp = isLookedUp
            });
            if (isUnknown)
            {
                AddNote(
                    invoice,
                    $"{payment.PaymentProviderAlias} gave no clear answer to the capture of {amountText} (transaction {payment.TransactionId}). It may have been captured. Capture again to find out, or check {payment.PaymentProviderAlias}.",
                    DateTime.UtcNow);
            }
        });

    /// <summary>
    /// Puts back what was known before, because the gateway was not asked after all.
    /// </summary>
    internal Task CancelCaptureAsync(Guid invoiceId, CaptureClaim claim) =>
        claim.Attempt is not { } attempt
            ? Task.CompletedTask
            : UpdateCaptureAsync(invoiceId, invoice =>
            {
                CaptureAttempts.Remove(invoice, attempt);
                if (claim.Before is { } before)
                {
                    CaptureAttempts.Save(invoice, before);
                }
            });

    /// <summary>
    /// Asks the provider to release what was authorised and not captured.
    /// </summary>
    /// <returns>True when the customer gets it back without staff doing anything.</returns>
    internal async Task<bool> ReleaseRemainderAsync(IPaymentProvider? provider, Payment payment, decimal authorized, decimal captured, CaptureClaim claim, string transactionId)
    {
        if (provider is not IPaymentCaptureProvider captures || OverriddenCapture.IsUsedBy(provider))
        {
            return false;
        }

        return await GatewayCallBudget.RunAsync(
            token => captures.ReleaseRemainderAsync(
                new PaymentCaptureRequest
                {
                    TransactionId = transactionId,
                    Amount = captured,
                    CurrencyCode = payment.CurrencyCode,
                    AuthorizedAmount = authorized,
                    IdempotencyKey = claim.Attempt?.GatewayKey
                },
                token),
            _ => false,
            logger,
            $"Release of the rest of payment {payment.Id}");
    }

    internal Task AddCaptureNoteAsync(Guid invoiceId, string note) =>
        UpdateCaptureAsync(invoiceId, invoice => AddNote(invoice, note, DateTime.UtcNow));

    /// <summary>
    /// Finds out whether an authorisation can be voided, although a capture of it gave no clear answer.
    /// </summary>
    /// <param name="payment">The authorised payment.</param>
    /// <param name="paymentCurrency">The currency of the payment.</param>
    /// <param name="getProvider">Gets the payment provider, or null when it is not there any more.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Null when nothing was captured, otherwise why it cannot be voided now, in words for staff.</returns>
    internal async Task<string?> SettleBeforeVoidAsync(
        Payment payment,
        string paymentCurrency,
        Func<Task<IPaymentProvider?>> getProvider,
        CancellationToken cancellationToken)
    {
        CaptureAttempt? open;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            open = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, cancellationToken) is { } invoice
                    ? CaptureAttempts.FindOpen(invoice, payment)
                    : null);
            scope.Complete();
        }

        if (open == null)
        {
            return null;
        }

        if (IsBeingSent(open, DateTime.UtcNow))
        {
            return BeingCaptured;
        }

        var askedUtc = DateTime.UtcNow;
        var found = await getProvider() is { } provider
            ? await LookUpCaptureAsync(provider, payment, open, paymentCurrency)
            : PaymentCaptureLookup.Unknown;
        if (found is { IsKnown: true, AmountCaptured: > 0m })
        {
            return found.IsPending
                ? $"The authorization cannot be voided. {WaitingForConfirmation}"
                : $"{payment.PaymentProviderAlias} has captured this payment, so the authorization cannot be voided. Capture it here to record the money, and refund it if you do not want to keep it.";
        }

        if (IsNothingTaken(found, open, askedUtc))
        {
            return await UpdateOpenCaptureAsync(payment, open, (invoice, current) => CloseAsNothingTaken(invoice, current, open))
                ? null
                : "The state of the capture has just changed. Reload the order and try again.";
        }

        await KeepOpenAsync(payment, open, found.IsKnown);
        return "A capture of this payment may have gone through, so the authorization cannot be voided yet. " + (found.IsKnown
            ? $"{payment.PaymentProviderAlias} can still process it. {TryAgainIn(open)}"
            : $"{payment.PaymentProviderAlias} did not say whether it did. Check it there. If the money was captured, use Mark Captured here. If not, void it there and use Mark as Voided here.");
    }

    /// <summary>
    /// Looks for a capture that went through after the gateway had said that it took nothing, and after a newer one was
    /// recorded. An event of it can look like news about the newer one, so the gateway is asked for the total.
    /// Only a gateway's event can bring one: a charge of the checkout is new money.
    /// </summary>
    /// <returns>Null when no such capture can exist or nothing more was taken, otherwise the payment and the total, or no total when the gateway did not say.</returns>
    internal async Task<(Payment Payment, decimal? Total)?> FindLateCaptureAsync(RecordPaymentParameters parameters, CancellationToken cancellationToken)
    {
        if (parameters is not { CaptureStatus: PaymentCaptureStatus.Captured, IsCapturedTotal: false } ||
            string.IsNullOrWhiteSpace(parameters.WebhookEventId) ||
            string.IsNullOrWhiteSpace(parameters.TransactionId))
        {
            return null;
        }

        Payment? payment;
        CaptureAttempt? closed;
        Invoice? invoiceOfPayment;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (payment, closed, invoiceOfPayment) = await scope.ExecuteWithContextAsync(async db =>
            {
                var recorded = await db.Payments.AsNoTracking().FirstOrDefaultAsync(
                    p => p.InvoiceId == parameters.InvoiceId &&
                         p.PaymentType == PaymentType.Payment &&
                         p.CaptureStatus == PaymentCaptureStatus.Captured &&
                         p.PaymentProviderAlias == parameters.ProviderAlias &&
                         (p.TransactionId == parameters.TransactionId ||
                          (parameters.OriginalTransactionId != null && p.TransactionId == parameters.OriginalTransactionId)),
                    cancellationToken);
                var invoice = recorded == null
                    ? null
                    : await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);
                return (recorded, invoice == null ? null : CaptureAttempts.FindClosedAsNothingTaken(invoice, recorded!), invoice);
            });
            scope.Complete();
        }

        if (payment == null || closed == null)
        {
            return null;
        }

        var target = await storeContext.ResolveStoreScopeTargetAsync(invoiceOfPayment?.StoreId, multiStoreService, cancellationToken);
        using var storeScope = storeContext.BeginResolvedStoreScope(target);
        var (registered, _) = await PaymentAccounts.GetProviderAsync(
            providerManager, storeContext, invoiceOfPayment?.ExtendedData, payment, cancellationToken);
        var found = registered == null
            ? PaymentCaptureLookup.Unknown
            : await LookUpCaptureAsync(registered.Provider, payment, closed, payment.CurrencyCode);
        return found switch
        {
            { IsKnown: true, IsPending: false } when found.AmountCaptured <= payment.Amount => null,
            { IsKnown: true, IsPending: false } => (payment, found.AmountCaptured),
            _ => (payment, null)
        };
    }

    /// <summary>
    /// Whether the gateway has clearly said that a capture took nothing. Right after the request that only means "not yet".
    /// </summary>
    private static bool IsNothingTaken(PaymentCaptureLookup found, CaptureAttempt attempt, DateTime askedUtc) =>
        found is { IsKnown: true, AmountCaptured: <= 0m } && askedUtc - attempt.SentUtc >= LatePaymentHandler.PayAnotherWayDelay;

    private static bool IsBeingSent(CaptureAttempt attempt, DateTime nowUtc) =>
        attempt.State == PaymentAttemptState.Sent && nowUtc - attempt.SentUtc < CaptureSentTimeout;

    private static string TryAgainIn(CaptureAttempt attempt)
    {
        var minutes = (int)Math.Ceiling((attempt.SentUtc + LatePaymentHandler.PayAnotherWayDelay - DateTime.UtcNow).TotalMinutes);
        return minutes <= 1 ? "Try again in 1 minute." : $"Try again in {minutes} minutes.";
    }

    private static void CloseAsNothingTaken(Invoice invoice, Payment payment, CaptureAttempt attempt)
    {
        CaptureAttempts.CloseAsNothingTaken(invoice, attempt, payment.TransactionId);
        AddNote(
            invoice,
            $"{payment.PaymentProviderAlias} says that it captured nothing for the earlier capture (transaction {payment.TransactionId}), so that capture is closed.",
            DateTime.UtcNow);
    }

    private Task KeepOpenAsync(Payment payment, CaptureAttempt open, bool isLookedUp)
    {
        var kept = open with
        {
            State = open.State == PaymentAttemptState.Pending ? PaymentAttemptState.Pending : PaymentAttemptState.Unknown,
            IsLookedUp = open.IsLookedUp || isLookedUp
        };
        return kept == open
            ? Task.CompletedTask
            : UpdateOpenCaptureAsync(payment, open, (invoice, _) => CaptureAttempts.Save(invoice, kept));
    }

    /// <summary>
    /// Changes an open capture, unless another request changed it since it was read.
    /// </summary>
    /// <returns>True when it was changed.</returns>
    private Task<bool> UpdateOpenCaptureAsync(Payment payment, CaptureAttempt open, Action<Invoice, Payment> update) =>
        WriteAsync($"Updating a capture for invoice {payment.InvoiceId}", async db =>
        {
            await OrderRowLock.AcquireInvoiceAsync(db, payment.InvoiceId, CancellationToken.None);
            var invoice = await db.Invoices.Include(i => i.Payments).FirstOrDefaultAsync(i => i.Id == payment.InvoiceId);
            if (invoice?.Payments?.FirstOrDefault(p => p.Id == payment.Id) is not { } current ||
                CaptureAttempts.FindOpen(invoice, current)?.IsSameRequest(open) != true)
            {
                return false;
            }

            update(invoice, current);
            await db.SaveChangesAsync();
            return true;
        });

    internal static bool IsUnknown(PaymentCaptureResult result) =>
        !result.Success && result.ErrorCode == PaymentCaptureErrorCodes.OutcomeUnknown;

    private static PaymentCaptureResult Unknown(string message) =>
        PaymentCaptureResult.Failure(message, PaymentCaptureErrorCodes.OutcomeUnknown);

    private static PaymentCaptureResult ToResult(PaymentCaptureLookup found, Payment payment)
    {
        var transactionId = found.TransactionId ?? payment.TransactionId!;
        return found.IsPending
            ? PaymentCaptureResult.Pending(transactionId, found.AmountCaptured, found.ReplacePaymentTransactionId)
            : PaymentCaptureResult.Successful(transactionId, found.AmountCaptured, found.ReplacePaymentTransactionId);
    }

    private static PaymentCaptureRequest CreateRequest(Payment payment, CaptureAttempt attempt, string paymentCurrency) => new()
    {
        TransactionId = payment.TransactionId!,
        Amount = attempt.SendsAmount ? attempt.Amount : null,
        CurrencyCode = paymentCurrency,
        AuthorizedAmount = payment.AuthorizedAmount ?? payment.Amount,
        IdempotencyKey = attempt.GatewayKey
    };

    private async Task<PaymentCaptureLookup> LookUpCaptureAsync(IPaymentProvider provider, Payment payment, CaptureAttempt attempt, string paymentCurrency) =>
        provider is not IPaymentCaptureProvider captures || string.IsNullOrWhiteSpace(payment.TransactionId)
            ? PaymentCaptureLookup.Unknown
            : await GatewayCallBudget.RunAsync(
                async token => await captures.GetCapturedAsync(CreateRequest(payment, attempt, paymentCurrency), token) ?? PaymentCaptureLookup.Unknown,
                _ => PaymentCaptureLookup.Unknown,
                logger,
                $"Looking up the capture of payment {payment.Id}");

    private static CaptureClaim DecideCapture(
        Invoice invoice,
        Payment payment,
        CapturePaymentParameters parameters,
        string paymentCurrency,
        Func<Invoice, PaymentStatusDetails> calculateStatus,
        ICurrencyService currencyService,
        DateTime nowUtc)
    {
        string Format(decimal amount) => currencyService.FormatAmount(amount, paymentCurrency);

        var same = CaptureAttempts.Find(invoice, payment.Id, parameters.IdempotencyKey);
        if (same != null && payment.CaptureStatus == PaymentCaptureStatus.Captured)
        {
            return new CaptureClaim { Repeated = payment };
        }

        if (payment.CaptureStatus != PaymentCaptureStatus.Authorized)
        {
            return new CaptureClaim
            {
                Refusal = payment.CaptureStatus == PaymentCaptureStatus.Captured
                    ? "Payment has already been captured."
                    : "Payment is no longer awaiting capture."
            };
        }

        var open = CaptureAttempts.FindOpen(invoice, payment);
        if (open != null && IsBeingSent(open, nowUtc))
        {
            return new CaptureClaim { Refusal = BeingCaptured };
        }

        var authorized = currencyService.Round(payment.AuthorizedAmount ?? payment.Amount, paymentCurrency);
        var owed = GetOwed(invoice, payment, paymentCurrency, calculateStatus, currencyService);
        if (parameters.IsManualCapture)
        {
            // Staff record money that the gateway has taken already, so it cannot be refused
            var recorded = parameters.Amount.HasValue ? currencyService.Round(parameters.Amount.Value, paymentCurrency) : authorized;
            return new CaptureClaim
            {
                Amount = recorded,
                Warning = recorded > owed.Total + owed.Tolerance
                    ? $"{Format(recorded)} was recorded, but the order only owed {Format(owed.Total)}. Refund the difference."
                    : null
            };
        }

        if (open is { State: PaymentAttemptState.Pending } && same?.GatewayKey == open.GatewayKey)
        {
            return new CaptureClaim { Repeated = payment };
        }

        var (amount, refusal) = invoice.IsDeleted || invoice.IsCancelled
            ? (0m, "This order is cancelled or deleted, so nothing can be captured for it. Void the authorization instead.")
            : ChooseAmount();
        if (open != null)
        {
            // It may have gone through, so the gateway is asked first, also when nothing is owed any more
            return new CaptureClaim
            {
                Attempt = open with { Key = CaptureAttempts.Shorten(parameters.IdempotencyKey) ?? open.Key },
                Before = open,
                Amount = open.Amount,
                CanRepeat = refusal == null && amount == open.Amount
            };
        }

        if (refusal != null)
        {
            return new CaptureClaim { Refusal = refusal };
        }

        var attempt = CaptureAttempts.Create(invoice, payment, parameters.IdempotencyKey, amount, parameters.Amount.HasValue || amount < authorized, nowUtc);
        return new CaptureClaim { Attempt = attempt, Amount = attempt.Amount };

        (decimal Amount, string? Refusal) ChooseAmount()
        {
            if (parameters.Amount is { } requested)
            {
                requested = currencyService.Round(requested, paymentCurrency);
                if (owed.Total > 0m && requested <= owed.Total + owed.Tolerance)
                {
                    return (requested, null);
                }

                return (0m, owed.Total > 0m
                    ? $"The order only owes {Format(owed.Total)}, so {Format(requested)} cannot be captured."
                    : NothingToCapture);
            }

            if (owed.WithoutRefunds <= 0m)
            {
                return (0m, owed.Total > 0m
                    ? $"Money was refunded on this order. Enter the amount to capture, up to {Format(owed.Total)}, or void the authorization."
                    : NothingToCapture);
            }

            return (authorized <= owed.WithoutRefunds + owed.Tolerance ? authorized : owed.WithoutRefunds, null);
        }
    }

    /// <summary>
    /// What the invoice still owes in the currency of the payment, less what other captures may be taking.
    /// </summary>
    /// <returns>
    /// The balance, the balance when refunded money is not asked for again, and the difference that gateways cause by
    /// rounding.
    /// </returns>
    private static (decimal Total, decimal WithoutRefunds, decimal Tolerance) GetOwed(
        Invoice invoice,
        Payment payment,
        string paymentCurrency,
        Func<Invoice, PaymentStatusDetails> calculateStatus,
        ICurrencyService currencyService)
    {
        var status = calculateStatus(invoice);
        var inFlight = CaptureAttempts.GetAmountInFlight(invoice, payment.Id);
        var total = Math.Max(0m, status.BalanceDue + status.RefundedNotOwed - inFlight);
        var withoutRefunds = Math.Max(0m, Math.Min(total, invoice.Total - status.TotalPaid - inFlight));
        var tolerance = PaymentService.GetProviderCurrencyRoundingTolerance([payment], paymentCurrency, currencyService);
        var factor = CaptureAttempts.GetExchangeFactor(invoice, payment);
        return (currencyService.Round(total * factor, paymentCurrency), currencyService.Round(withoutRefunds * factor, paymentCurrency), tolerance);
    }

    private async Task UpdateCaptureAsync(Guid invoiceId, Action<Invoice> update)
    {
        try
        {
            await WriteAsync($"Saving the state of a capture for invoice {invoiceId}", async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId) is { } invoice)
                {
                    update(invoice);
                    await db.SaveChangesAsync();
                }

                return true;
            });
        }
        catch (Exception ex)
        {
            // The attempt stays "sent", so a retry asks the gateway first
            logger.LogError(ex, "Failed to save the state of a capture for invoice {InvoiceId}.", invoiceId);
        }
    }
}
