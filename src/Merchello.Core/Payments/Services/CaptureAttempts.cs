using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The captures of an invoice's authorised payments, kept in <see cref="Invoice.ExtendedData"/>.
/// </summary>
internal static class CaptureAttempts
{
    internal const string Key = "PaymentCaptureAttempts";
    private const int MaxAttempts = 20;

    /// <summary>
    /// The last capture of a payment that may have taken money which is not on the payment yet, or null.
    /// </summary>
    internal static CaptureAttempt? FindOpen(Invoice invoice, Payment payment)
    {
        if (payment.CaptureStatus != PaymentCaptureStatus.Authorized)
        {
            return null;
        }

        // The gateway's webhook ends the wait for a pending capture
        var isPending = PaymentService.HasPendingCaptureForPayment(invoice.ExtendedData, null, payment.Id);
        return Read(invoice)
                .Select(a => a.PaymentId == Guid.Empty ? a with { PaymentId = payment.Id, Amount = payment.Amount } : a) // Unreadable, so it can be of any payment
                .LastOrDefault(a => a.PaymentId == payment.Id && a.IsOpen && (a.State != PaymentAttemptState.Pending || isPending)) ??
            (isPending ? CreateForOlderPending(invoice, payment) : null);
    }

    /// <summary>
    /// Merchello 2.14 and earlier saved a pending capture without its amount or time. It changed the invoice when it was
    /// sent, so it is not newer than the last change.
    /// </summary>
    private static CaptureAttempt CreateForOlderPending(Invoice invoice, Payment payment) => new()
    {
        PaymentId = payment.Id,
        GatewayKey = $"pending-{payment.Id:N}",
        Number = 0,
        Amount = payment.Amount,
        State = PaymentAttemptState.Pending,
        StartedUtc = invoice.DateUpdated,
        SentUtc = invoice.DateUpdated
    };

    /// <summary>
    /// The last capture of a payment that was asked for with this key.
    /// </summary>
    internal static CaptureAttempt? Find(Invoice invoice, Guid paymentId, string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : Read(invoice).LastOrDefault(a => a.PaymentId == paymentId && a.Key == Shorten(key));

    /// <summary>
    /// What captures of the other payments may take from the balance, in the currency of the invoice.
    /// </summary>
    internal static decimal GetAmountInFlight(Invoice invoice, Guid exceptPaymentId) =>
        (invoice.Payments ?? [])
            .Where(p => p.Id != exceptPaymentId)
            .Sum(p => FindOpen(invoice, p) is { } open && GetExchangeFactor(invoice, p) is var factor and > 0m ? open.Amount / factor : 0m);

    /// <summary>
    /// What an amount in the currency of the invoice is multiplied by to get it in the currency of a payment. 0 when the
    /// rate is not known.
    /// </summary>
    internal static decimal GetExchangeFactor(Invoice invoice, Payment payment)
    {
        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.IsNullOrWhiteSpace(payment.CurrencyCode) ||
            string.Equals(invoice.CurrencyCode, payment.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        // Compared through the store currency
        var invoiceRate = string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase)
            ? 1m
            : invoice.PricingExchangeRate ?? 0m;
        var paymentRate = string.Equals(payment.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase)
            ? 1m
            : payment is { Amount: > 0m, AmountInStoreCurrency: > 0m } ? payment.AmountInStoreCurrency.Value / payment.Amount : 0m;
        return paymentRate > 0m ? invoiceRate / paymentRate : 0m;
    }

    internal static CaptureAttempt Create(Invoice invoice, Payment payment, string? key, decimal amount, bool sendsAmount, DateTime nowUtc)
    {
        var number = Read(invoice).Where(a => a.PaymentId == payment.Id).Select(a => a.Number).DefaultIfEmpty().Max() + 1;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{payment.Id:N}\n{key}\n{amount:G29}\n{number}")));
        return new CaptureAttempt
        {
            PaymentId = payment.Id,
            Key = Shorten(key),
            GatewayKey = Convert.ToHexStringLower(hash)[..32],
            Number = number,
            Amount = amount,
            SendsAmount = sendsAmount,
            State = PaymentAttemptState.Sent,
            StartedUtc = nowUtc,
            SentUtc = nowUtc
        };
    }

    internal static void Save(Invoice invoice, CaptureAttempt attempt)
    {
        var attempts = Read(invoice);
        attempts.RemoveAll(a => a.GatewayKey == attempt.GatewayKey);
        attempts.Add(attempt);
        Write(invoice, attempts);
    }

    /// <summary>
    /// Saves how a capture ended that the gateway accepted. Part of the transaction that saves the payment.
    /// </summary>
    internal static void SaveOutcome(Invoice invoice, CaptureClaim claim, PaymentAttemptState state, decimal amount)
    {
        if (claim.Attempt == null)
        {
            return;
        }

        Save(invoice, claim.Attempt with { State = state, Amount = amount });
        if (state == PaymentAttemptState.Paid)
        {
            EndWait(invoice, claim.Attempt.PaymentId);
        }
    }

    /// <summary>
    /// Closes a capture without a clear answer, because the gateway has said that it took nothing.
    /// </summary>
    internal static void CloseAsNothingTaken(Invoice invoice, CaptureAttempt attempt, string? authorizationId)
    {
        Save(invoice, attempt with
        {
            State = PaymentAttemptState.Failed,
            ClosedBecause = "Nothing taken, according to the gateway",
            AuthorizationId = authorizationId
        });
        EndWait(invoice, attempt.PaymentId);
        PaymentService.RemovePendingCaptureEntry(invoice.ExtendedData, null, attempt.PaymentId);
    }

    /// <summary>
    /// The last capture that was closed because the gateway said that it took nothing, or null. It can still go through
    /// later, next to a newer capture. Not when the payment now has the ID of the newer one: then every other capture is
    /// recorded as a payment of its own.
    /// </summary>
    internal static CaptureAttempt? FindClosedAsNothingTaken(Invoice invoice, Payment payment) =>
        payment is { CaptureStatus: PaymentCaptureStatus.Captured, PaymentType: PaymentType.Payment }
            ? Read(invoice).LastOrDefault(a =>
                a.PaymentId == payment.Id &&
                a is { State: PaymentAttemptState.Failed, ClosedBecause: not null } &&
                (a.AuthorizationId ?? payment.TransactionId) == payment.TransactionId)
            : null;

    /// <summary>
    /// A pending capture also makes the shopper wait. See <see cref="InFlightPayment"/>.
    /// </summary>
    private static void EndWait(Invoice invoice, Guid paymentId)
    {
        if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.PendingPaymentTransactionId, out var value) &&
            value.UnwrapJsonElement()?.ToString() is { } transactionId &&
            PaymentService.TryResolvePendingCapturePaymentId(invoice.ExtendedData, transactionId, out var pendingId) &&
            pendingId == paymentId)
        {
            InFlightPayment.End(invoice, null, transactionId);
        }
    }

    internal static void Remove(Invoice invoice, CaptureAttempt attempt)
    {
        var attempts = Read(invoice);
        attempts.RemoveAll(a => a.GatewayKey == attempt.GatewayKey);
        Write(invoice, attempts);
    }

    // A caller's key can be of any length
    internal static string? Shorten(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : key.Trim() is { Length: > 100 } text
                ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
                : key.Trim();

    private static List<CaptureAttempt> Read(Invoice invoice) =>
        StoredAttempts.Read(invoice, Key, () => new CaptureAttempt
        {
            PaymentId = Guid.Empty,
            GatewayKey = "unreadable",
            Number = 0,
            Amount = 0m,
            State = PaymentAttemptState.Unknown,
            // The gateway never got this key, so it must be too old to be sent again
            StartedUtc = DateTime.UnixEpoch,
            SentUtc = invoice.DateUpdated
        });

    private static void Write(Invoice invoice, List<CaptureAttempt> attempts)
    {
        if (attempts.Count == 0)
        {
            invoice.ExtendedData.Remove(Key);
            return;
        }

        var closed = attempts.Where(a => !a.IsOpen).SkipLast(MaxAttempts).ToHashSet();
        invoice.ExtendedData[Key] = JsonSerializer.Serialize(attempts.Where(a => !closed.Contains(a)));
    }
}
