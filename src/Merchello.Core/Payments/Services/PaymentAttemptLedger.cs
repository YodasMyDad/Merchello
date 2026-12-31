using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Saves <see cref="PaymentAttempt"/>s around every call that can charge a shopper: <see cref="StartAsync"/> before it and
/// <see cref="FinishAsync"/> after it. The start is saved while the invoices of the basket are locked in the database, so
/// of two payments at the same moment only one gets through, also on two servers.
/// See "Payment attempts" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal sealed partial class PaymentAttemptLedger(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentProviderManager providerManager,
    ILogger logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
{
    /// <summary>
    /// The longest a request can wait for a gateway. After this the server that sent it is gone.
    /// </summary>
    private static readonly TimeSpan SentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A gateway forgets a key after a while, and would then charge again. Stripe keeps it for at least 24 hours, see
    /// https://docs.stripe.com/api/idempotent_requests
    /// </summary>
    private static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(20);

    /// <summary>
    /// Asks for permission to send a payment to the gateway.
    /// </summary>
    internal async Task<PaymentAttemptClaim> StartAsync(PaymentAttemptRequest request, CancellationToken cancellationToken)
    {
        if (request.InvoiceId == Guid.Empty)
        {
            return new PaymentAttemptClaim { InvoiceId = Guid.Empty };
        }

        if (!await TryReadStoreSettingsAsync(request.InvoiceId, cancellationToken))
        {
            return new PaymentAttemptClaim
            {
                InvoiceId = request.InvoiceId,
                Refusal = request.IsConfirmation
                    ? PaymentResult.TransientFailure("The store settings could not be read.") // The money may have moved already
                    : NotSent("Your payment could not be started and nothing was charged. Please try again.")
            };
        }

        while (true)
        {
            var claim = new PaymentAttemptClaim { InvoiceId = request.InvoiceId };
            List<PaymentAttempt> openInBrowser = [];
            await TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                (claim, openInBrowser) = await scope.ExecuteWriteWithContextAsync(db => StartCoreAsync(db, request, cancellationToken));
                scope.Complete();
            }, logger, $"Starting a payment for invoice {request.InvoiceId}", cancellationToken);
            if (openInBrowser.Count == 0)
            {
                return claim;
            }

            foreach (var attempt in openInBrowser)
            {
                await CloseInBrowserAsync(request.InvoiceId, attempt);
            }
        }
    }

    /// <summary>
    /// The customer may just have paid, so an older payment link must not take the money again.
    /// </summary>
    private async Task ClosePaymentLinksAsync(Guid invoiceId)
    {
        try
        {
            await new PaymentLinkCloser(efCoreScopeProvider, providerManager, logger, storeContext, multiStoreService).CloseAllAsync(
                invoiceId,
                "The payment link was closed, because the customer made another payment that is not confirmed yet. If that payment fails, create a new link.",
                PaymentLinkCloser.ShortLimit);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to close the payment links of invoice {InvoiceId} after an unclear payment.", invoiceId);
        }
    }

    /// <summary>
    /// Saves what the gateway answered.
    /// </summary>
    /// <param name="claim">The attempt.</param>
    /// <param name="answer">What the provider made of the gateway's answer.</param>
    /// <param name="wasSentWithoutKey">The gateway did not accept the idempotency key.</param>
    /// <returns>What the answer really says. See <see cref="PaymentAttempts.Interpret"/>.</returns>
    internal async Task<PaymentResult> FinishAsync(PaymentAttemptClaim claim, PaymentResult answer, bool wasSentWithoutKey = false)
    {
        if (claim.Attempt is not { } started)
        {
            return PaymentAttempts.Interpret(claim.Before, null, answer);
        }

        try
        {
            var result = await WriteAsync($"Saving the outcome of a payment for invoice {claim.InvoiceId}", async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, claim.InvoiceId, CancellationToken.None);
                if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == claim.InvoiceId) is not { } invoice)
                {
                    return PaymentAttempts.Interpret(claim.Before, null, answer);
                }

                var nowUtc = DateTime.UtcNow;
                var now = PaymentAttempts.Find(invoice, started.Key);
                if (PaymentAttempts.IsNotFound(answer) && claim.Confirms.Any(id => InFlightPayment.IsOwnSession(invoice, started.ProviderAlias, id)))
                {
                    // We opened this payment at the gateway ourselves, so it exists and may be paid
                    answer = PaymentResult.TransientFailure(answer.ErrorMessage ?? "The payment could not be looked up.", answer.ErrorCode);
                }

                if (wasSentWithoutKey)
                {
                    AddNote(
                        invoice,
                        $"{started.ProviderAlias} does not accept idempotency keys for your account, so it cannot recognise a repeated payment. " +
                        $"Check in {started.ProviderAlias} that this order was charged only once, and ask {started.ProviderAlias} to allow these keys.",
                        nowUtc);
                }

                var interpreted = PaymentAttempts.Interpret(claim.Before, now, answer);
                if (interpreted is { Success: true, SkipPaymentRecording: false, Status: PaymentResultStatus.Completed or PaymentResultStatus.Authorized })
                {
                    await db.SaveChangesAsync();
                    return interpreted; // The payment itself is saved by the caller
                }

                var next = PaymentAttempts.Apply(
                    now ?? started,
                    claim.Before,
                    interpreted,
                    isRefusedRetry: interpreted.IsTransientFailure && !answer.IsTransientFailure);
                if (next.State != PaymentAttemptState.Paid && next.MayBeCharged && !KeepWaiting(invoice, next, nowUtc))
                {
                    interpreted = PaymentAttempts.CreateFailure(answer);
                    next = next with { State = PaymentAttemptState.Failed };
                }

                PaymentAttempts.Save(invoice, next);
                if (!next.MayBeCharged && (claim.StartedTheWait || claim.Before is { MayBeCharged: true }) && !PaymentAttempts.HasOpen(invoice))
                {
                    InFlightPayment.Clear(invoice);
                }

                AddNote(invoice, DescribeForStaff(next, interpreted), nowUtc);
                await db.SaveChangesAsync();
                return interpreted;
            });
            if (result is { Success: false, IsTransientFailure: true })
            {
                logger.LogWarning(
                    "Nobody knows yet whether {Provider} payment {Reference} for invoice {InvoiceId} was charged. The answer was {ErrorCode}: {Message}",
                    started.ProviderAlias,
                    result.GatewayReference ?? result.TransactionId ?? started.TransactionId,
                    claim.InvoiceId,
                    answer.ErrorCode,
                    answer.ErrorMessage);
            }

            if (result is { Success: false, IsTransientFailure: true } or { Status: PaymentResultStatus.Pending })
            {
                await ClosePaymentLinksAsync(claim.InvoiceId);
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save the outcome of a {Provider} payment for invoice {InvoiceId}.", started.ProviderAlias, claim.InvoiceId);
            return PaymentAttempts.Interpret(claim.Before, null, answer);
        }
    }

    /// <summary>
    /// Puts back what was known before, because the gateway was not asked after all.
    /// </summary>
    internal async Task CancelAsync(PaymentAttemptClaim claim)
    {
        if (claim.Attempt is not { } started)
        {
            return;
        }

        await UpdateAsync(claim.InvoiceId, started.ProviderAlias, invoice =>
        {
            if (claim.Before is { } before)
            {
                PaymentAttempts.Save(invoice, before);
            }
            else
            {
                PaymentAttempts.Remove(invoice, started.Key);
            }

            if (claim.StartedTheWait)
            {
                InFlightPayment.Clear(invoice);
            }
        });
    }

    /// <summary>
    /// Ends an attempt that took no money although the gateway accepted it.
    /// </summary>
    internal Task EndAsync(Guid invoiceId, string? key, string providerAlias) =>
        UpdateAsync(invoiceId, providerAlias, invoice =>
        {
            PaymentAttempts.MarkFailed(invoice, key);
            if (!PaymentAttempts.HasOpen(invoice))
            {
                InFlightPayment.Clear(invoice);
            }
        });

    /// <summary>
    /// The gateway took the money, but the payment could not be saved.
    /// </summary>
    internal async Task MarkUnsavedAsync(Guid invoiceId, string providerAlias, string? key, PaymentResult takenPayment)
    {
        await UpdateAsync(invoiceId, providerAlias, invoice =>
        {
            var nowUtc = DateTime.UtcNow;
            key ??= PaymentAttempts.GetDerivedKey(providerAlias, takenPayment.TransactionId);
            var attempt = PaymentAttempts.Find(invoice, key) ?? new PaymentAttempt
            {
                Key = key,
                ProviderAlias = providerAlias,
                GatewayInvoiceId = invoiceId,
                State = PaymentAttemptState.Sent,
                SentUtc = nowUtc
            };
            attempt = attempt with
            {
                State = PaymentAttemptState.Unknown,
                TransactionId = takenPayment.TransactionId ?? attempt.TransactionId,
                GatewayReference = takenPayment.GatewayReference ?? attempt.GatewayReference
            };
            InFlightPayment.TryMark(invoice, providerAlias, GetReference(attempt), attemptStartedUtc: null, nowUtc);
            PaymentAttempts.Save(invoice, attempt);
            AddNote(
                invoice,
                $"{providerAlias} took a payment that could not be saved on this order (transaction {GetReference(attempt)}). Check {providerAlias} before taking another payment.",
                nowUtc);
        });
    }

    /// <summary>
    /// Whether the gateway's payment is already recorded on another invoice of the same basket, so it is not lost. The
    /// attempt then ends on this invoice.
    /// </summary>
    internal async Task<bool> EndIfRecordedElsewhereAsync(RecordPaymentParameters payment)
    {
        try
        {
            return await WriteAsync($"Looking for a payment of invoice {payment.InvoiceId} on the other invoices", async db =>
            {
                var invoiceIds = await LatePaymentHandler.LockInvoiceAndBasketAsync(db, payment.InvoiceId, CancellationToken.None);
                var invoices = await LatePaymentHandler.LoadEachAsync(
                    db.Invoices.Include(i => i.Payments).Where(i => !i.IsDeleted),
                    invoiceIds,
                    CancellationToken.None);
                var isElsewhere = invoices.Any(i => i.Id != payment.InvoiceId &&
                    (i.Payments!.Any(p => p.TransactionId == payment.TransactionId) ||
                     (!string.IsNullOrWhiteSpace(payment.GatewayReference) && PaymentGatewayReferences.IsKnown(i, payment.GatewayReference.Trim()))));
                if (isElsewhere &&
                    invoices.FirstOrDefault(i => i.Id == payment.InvoiceId) is { } invoice &&
                    PaymentAttempts.MarkPaid(invoice, PaymentAttempts.GetKey(payment.IdempotencyKey), payment.TransactionId, payment.GatewayReference))
                {
                    if (!PaymentAttempts.HasOpen(invoice))
                    {
                        InFlightPayment.Clear(invoice);
                    }

                    await db.SaveChangesAsync();
                }

                return isElsewhere;
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not look for payment {TransactionId} on the other invoices of the order.", payment.TransactionId);
            return false;
        }
    }

    /// <summary>
    /// Finds the recorded payment of an attempt, on this invoice or on another one of its basket.
    /// </summary>
    /// <returns>The payment, or null when there is none or its money was given back.</returns>
    internal async Task<Payment?> FindPaymentAsync(Guid invoiceId, string? idempotencyKey, string? reference, CancellationToken cancellationToken)
    {
        var key = PaymentAttempts.GetKey(idempotencyKey);
        using var scope = efCoreScopeProvider.CreateScope();
        var payment = await scope.ExecuteWithContextAsync(async db =>
        {
            var basketId = await db.Invoices.Where(i => i.Id == invoiceId).Select(i => i.BasketId).FirstOrDefaultAsync(cancellationToken);
            var invoices = await LatePaymentHandler.LoadEachAsync(
                db.Invoices.AsNoTracking().Include(i => i.Payments).Where(i => !i.IsDeleted),
                await LatePaymentHandler.GetInvoiceIdsAsync(db, basketId, invoiceId, cancellationToken),
                cancellationToken);
            var attempts = key == null ? [] : invoices.Select(i => PaymentAttempts.Find(i, key)).OfType<PaymentAttempt>().ToList();
            return invoices
                .Where(i => LatePaymentHandler.GetHeldGatewayMoney(i.Payments) > 0m)
                .Select(i => i.Payments!.FirstOrDefault(p =>
                    p is { PaymentSuccess: true, PaymentType: PaymentType.Payment } &&
                    ((key != null && p.IdempotencyKey == key) ||
                     string.Equals(p.TransactionId, reference?.Trim(), StringComparison.Ordinal) ||
                     attempts.Any(a => a.IsNamed(p.TransactionId) ||
                                       (a.GatewayReference != null && PaymentGatewayReferences.Find(i, i.Payments!.ToList(), a.GatewayReference) == p)))))
                .FirstOrDefault(p => p != null);
        });
        scope.Complete();
        return payment;
    }

    /// <summary>
    /// Saves on the invoice that the money of an attempt arrived. Part of the transaction that saves the payment.
    /// </summary>
    internal static async Task MarkPaidAsync(MerchelloDbContext db, Payment payment, string? key, string? gatewayReference, CancellationToken cancellationToken)
    {
        if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, cancellationToken) is not { } invoice)
        {
            return;
        }

        var isKnown = PaymentAttempts.MarkPaid(invoice, key, payment.TransactionId, gatewayReference);
        if (!PaymentAttempts.HasOpen(invoice))
        {
            // Otherwise the order would wait again when this payment is refunded
            InFlightPayment.End(invoice, payment.PaymentProviderAlias, isKnown ? null : gatewayReference ?? payment.TransactionId);
        }
    }

    /// <summary>
    /// Staff recorded a payment by hand, which settles the one they were asked to look up.
    /// </summary>
    internal static async Task MarkSettledByStaffAsync(MerchelloDbContext db, Payment payment, CancellationToken cancellationToken)
    {
        if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, cancellationToken) is { } invoice)
        {
            MarkSettledByStaff(invoice, payment.Id);
        }
    }

    internal static void MarkSettledByStaff(Invoice invoice, Guid paymentId)
    {
        if (PaymentAttempts.MarkSettledByPayment(invoice, paymentId) && !PaymentAttempts.HasOpen(invoice))
        {
            InFlightPayment.Clear(invoice);
        }
    }

    /// <summary>
    /// The provider and the work after a payment need the settings of the invoice's store. They are read before the attempt is saved,
    /// because an attempt that stays open although nothing was sent would make the shopper wait.
    /// </summary>
    private async Task<bool> TryReadStoreSettingsAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        if (storeSettingsService == null)
        {
            return true;
        }

        try
        {
            Guid? storeId;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                storeId = await scope.ExecuteWithContextAsync(async db => await db.Invoices
                    .Where(i => i.Id == invoiceId)
                    .Select(i => i.StoreId)
                    .FirstOrDefaultAsync(cancellationToken));
                scope.Complete();
            }

            await storeSettingsService.EnsureReadableAsync(storeContext, storeId, multiStoreService, cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Not sending a payment for invoice {InvoiceId}: the store settings could not be read.", invoiceId);
            return false;
        }
    }

    private async Task<(PaymentAttemptClaim Claim, List<PaymentAttempt> OpenInBrowser)> StartCoreAsync(
        MerchelloDbContext db,
        PaymentAttemptRequest request,
        CancellationToken cancellationToken)
    {
        var invoiceIds = await LatePaymentHandler.LockInvoiceAndBasketAsync(db, request.InvoiceId, cancellationToken);
        var invoices = (await LatePaymentHandler.LoadEachAsync(
                db.Invoices.Include(i => i.Payments).Where(i => !i.IsDeleted),
                invoiceIds,
                cancellationToken))
            .OrderByDescending(i => i.Id == request.InvoiceId)
            .ThenByDescending(i => i.DateCreated)
            .ToList();
        if (invoices.FirstOrDefault(i => i.Id == request.InvoiceId) is not { } invoice)
        {
            return (new PaymentAttemptClaim { InvoiceId = request.InvoiceId }, []);
        }

        var nowUtc = DateTime.UtcNow;
        var owner = invoices.FirstOrDefault(i => PaymentAttempts.Find(i, request.Key) != null) ??
                    invoices.FirstOrDefault(i => PaymentAttempts.FindNamed(i, request.References) != null);
        var before = owner == null
            ? null
            : PaymentAttempts.Find(owner, request.Key) ?? PaymentAttempts.FindNamed(owner, request.References);
        var key = before?.Key ?? request.Key;
        if (Refuse(request, invoice, invoices, owner, before, key, nowUtc) is { } refusal)
        {
            logger.LogInformation(
                "Not sending a {Provider} payment for invoice {InvoiceId}: {Reason} (known state: {State}).",
                request.ProviderAlias,
                request.InvoiceId,
                refusal.ErrorMessage,
                before?.State);
            return (new PaymentAttemptClaim { InvoiceId = invoice.Id, Before = before, Refusal = refusal }, []);
        }

        var openInBrowser = PaymentAttempts.GetOpenInBrowser(invoices, key);
        if (openInBrowser.Count > 0 && !request.IsExtraCharge)
        {
            return (new PaymentAttemptClaim { InvoiceId = invoice.Id }, openInBrowser);
        }

        var attempt = new PaymentAttempt
        {
            Key = key,
            ProviderAlias = request.ProviderAlias,
            GatewayInvoiceId = before?.GatewayInvoiceId ?? invoice.Id,
            State = request.IsConfirmedInBrowser ? PaymentAttemptState.NeedsAction : PaymentAttemptState.Sent,
            IsOpenInBrowser = request.IsConfirmedInBrowser,
            StartedUtc = before is { State: PaymentAttemptState.Failed } ? nowUtc : before?.StartedUtc ?? nowUtc,
            SentUtc = nowUtc,
            GatewayReference = before?.GatewayReference,
            TransactionId = before?.TransactionId ?? (request.IsConfirmedInBrowser ? request.References.FirstOrDefault() : null),
            UnclearAnswers = before is { MayBeCharged: true } ? before.UnclearAnswers : 0,
            RefusedRetries = before is { MayBeCharged: true } ? before.RefusedRetries : 0,
            IsServerKey = !request.IsClientKey,
            IsSettledByStaff = before is { IsSettledByStaff: true } ||
                               (before is { State: PaymentAttemptState.Unsettled } && owner is { IsCancelled: true } && !LatePaymentHandler.WasCancelledByCheckout(owner))
        };
        if (owner != null && owner != invoice)
        {
            // From here on an event about this payment goes to the invoice being paid now
            PaymentAttempts.Remove(owner, key);
            logger.LogInformation(
                "Payment for invoice {InvoiceId} continues attempt {GatewayReference} of invoice {FirstInvoiceId}.",
                invoice.Id,
                attempt.GatewayReference,
                owner.Id);
        }

        PaymentAttempts.Save(invoice, attempt);
        var startsTheWait = request is { IsExtraCharge: false, IsConfirmedInBrowser: false } && !invoice.IsCancelled && !InFlightPayment.IsMarked(invoice);
        if (startsTheWait)
        {
            InFlightPayment.Mark(invoice, request.ProviderAlias, GetReference(attempt), nowUtc);
        }

        await db.SaveChangesAsync(cancellationToken);
        return (new PaymentAttemptClaim { InvoiceId = invoice.Id, Attempt = attempt, Before = before, StartedTheWait = startsTheWait, Confirms = request.IsConfirmation ? request.References : [] }, []);
    }

    /// <returns>Why the gateway must not be asked, or null.</returns>
    private static PaymentResult? Refuse(
        PaymentAttemptRequest request,
        Invoice invoice,
        List<Invoice> invoices,
        Invoice? owner,
        PaymentAttempt? before,
        string key,
        DateTime nowUtc)
    {
        if (before != null && owner != invoice &&
            (before.State == PaymentAttemptState.Paid ||
             (before.GatewayReference is { } reference && invoices.Any(i => i != invoice && PaymentGatewayReferences.IsKnown(i, reference)))))
        {
            return PaymentResult.TransientFailure("This payment was already received for an earlier version of the order.");
        }

        if (request.IsConfirmation)
        {
            return null;
        }

        if (before is { State: PaymentAttemptState.Sent } && nowUtc - before.SentUtc < SentTimeout)
        {
            return NotSent("Payment is already being processed. Please wait.");
        }

        // The browser cannot confirm a payment twice, so it needs a new one
        if (request.IsConfirmedInBrowser && before is { MayBeCharged: true } or { State: PaymentAttemptState.Paid })
        {
            return NotSent(LatePaymentHandler.GetPaymentHold(invoices, nowUtc)?.Message ?? "This payment was already made.");
        }

        // Paid and still payable means that the money was given back, or was not enough
        if (before is { State: PaymentAttemptState.Failed or PaymentAttemptState.Paid } && request.IsClientKey)
        {
            return PaymentAttempts.CreateFailure();
        }

        if (request.IsExtraCharge)
        {
            return null;
        }

        var isForgotten = before is { State: not PaymentAttemptState.Failed } && nowUtc - (before.StartedUtc ?? before.SentUtc) > KeyLifetime;
        // Asking about an unsettled payment again cannot help, so it is held like any other
        var isSamePayment = before is { MayBeCharged: true, State: not PaymentAttemptState.Unsettled } &&
                            !isForgotten &&
                            string.Equals(before.ProviderAlias, request.ProviderAlias, StringComparison.OrdinalIgnoreCase) &&
                            !PaymentAttempts.HasOtherOpen(invoices, key) &&
                            !invoices.Any(i => i.IsCancelled && LatePaymentHandler.GetHeldGatewayMoney(i.Payments) > 0m);
        if (!isSamePayment && LatePaymentHandler.GetPaymentHold(invoices, nowUtc) is { } hold)
        {
            return NotSent(hold.Message);
        }

        // The shopper was warned already, or the order waited for weeks. They pay with a new key.
        return isForgotten && request.IsClientKey ? PaymentAttempts.CreateFailure() : null;
    }

    private static PaymentResult NotSent(string message) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = message,
        IsTransientFailure = true,
        WasNotSent = true
    };

    /// <returns>False when the gateway has already reported that the payment failed.</returns>
    private static bool KeepWaiting(Invoice invoice, PaymentAttempt attempt, DateTime nowUtc) =>
        InFlightPayment.TryMark(
            invoice,
            attempt.ProviderAlias,
            GetReference(attempt),
            // A failure without a name can only be about this payment when the client gave no key for it
            attempt.IsServerKey ? attempt.SentUtc : null,
            nowUtc);

    /// <summary>
    /// A 3D Secure window that is still open could complete its payment after another one was made.
    /// </summary>
    private async Task CloseInBrowserAsync(Guid invoiceId, PaymentAttempt attempt)
    {
        var isClosed = false;
        try
        {
            isClosed = await providerManager.GetProviderAsync(attempt.ProviderAlias, requireEnabled: false, CancellationToken.None) is { } provider &&
                       await provider.Provider.VoidPaymentAsync(attempt.TransactionId!, CancellationToken.None) is { Success: true };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not cancel {Provider} payment {TransactionId}.", attempt.ProviderAlias, attempt.TransactionId);
        }

        await WriteAsync($"Ending an open payment for invoice {invoiceId}", async db =>
        {
            var invoiceIds = await LatePaymentHandler.LockInvoiceAndBasketAsync(db, invoiceId, CancellationToken.None);
            var invoices = await LatePaymentHandler.LoadEachAsync(db.Invoices.Where(i => !i.IsDeleted), invoiceIds, CancellationToken.None);
            foreach (var invoice in invoices)
            {
                if (PaymentAttempts.Find(invoice, attempt.Key) is not
                    { State: PaymentAttemptState.NeedsAction or PaymentAttemptState.Failed, IsOpenInBrowser: true } current)
                {
                    continue;
                }

                PaymentAttempts.Save(invoice, current with
                {
                    State = isClosed ? PaymentAttemptState.Failed : PaymentAttemptState.Unknown,
                    IsOpenInBrowser = false
                });
                if (!isClosed)
                {
                    // It was completed at the same moment, or the gateway could not be reached
                    InFlightPayment.Mark(invoice, current.ProviderAlias, GetReference(current), DateTime.UtcNow);
                }
            }

            await db.SaveChangesAsync();
            return true;
        });
    }

    private async Task UpdateAsync(Guid invoiceId, string providerAlias, Action<Invoice> update)
    {
        if (invoiceId == Guid.Empty)
        {
            return;
        }

        try
        {
            await WriteAsync($"Saving the state of a payment for invoice {invoiceId}", async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted) is not { } invoice)
                {
                    return false;
                }

                update(invoice);
                await db.SaveChangesAsync();
                return true;
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save the state of a {Provider} payment for invoice {InvoiceId}.", providerAlias, invoiceId);
        }
    }

    /// <summary>
    /// Saves what is known about a payment that was already sent, so it is not given up when it loses to another write.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operationName, Func<MerchelloDbContext, Task<T>> write)
    {
        T result = default!;
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            result = await scope.ExecuteWriteWithContextAsync(write);
            scope.Complete();
        }, logger, operationName, CancellationToken.None);
        return result;
    }

    private static string? GetReference(PaymentAttempt attempt) => attempt.GatewayReference ?? attempt.TransactionId;

    private static string? DescribeForStaff(PaymentAttempt attempt, PaymentResult answer)
    {
        var provider = attempt.ProviderAlias;
        var reference = GetReference(attempt);
        return attempt.State switch
        {
            PaymentAttemptState.Unknown =>
                $"A payment attempt via {provider} ended without a confirmed outcome. The customer may have been charged: check {provider} " +
                (reference == null ? $"for order {attempt.GatewayInvoiceId} " : $"for reference {reference} ") +
                "before taking another payment.",
            PaymentAttemptState.Unsettled =>
                $"The customer tried to pay again with other details, and {provider} did not say what became of the first payment. Checkout takes no other payment for this order until you settle it. " +
                $"Look in {provider} for {(reference == null ? $"idempotency key {attempt.Key}" : $"payment {reference}")}. If it was paid, record the payment here. If it was not paid, cancel this invoice, and the customer can pay again.",
            PaymentAttemptState.Failed when attempt.IsSettledByStaff =>
                "The earlier payment was settled when its invoice was cancelled. Nothing was charged for this invoice yet, and the customer can pay again.",
            PaymentAttemptState.Failed when answer.Refunds is { Count: > 0 } =>
                $"Payment {reference} was already refunded in full at {provider}, so it does not pay for this order. The customer can pay again.",
            _ => null
        };
    }

    private static void AddNote(Invoice invoice, string? description, DateTime nowUtc)
    {
        invoice.DateUpdated = nowUtc;
        if (description != null && invoice.Notes.All(n => n.Description != description))
        {
            invoice.Notes.Add(new InvoiceNote
            {
                DateCreated = nowUtc,
                Author = "System",
                VisibleToCustomer = false,
                Description = description
            });
        }
    }
}
