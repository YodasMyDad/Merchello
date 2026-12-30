using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The only place that sets or clears the "a payment is still being confirmed" state on an invoice, which stops other
/// payments. The state is several values in <see cref="Invoice.ExtendedData"/> that belong together, so they are always
/// written as a whole. What is known about each payment is in <see cref="PaymentAttempts"/>.
/// See "Payments in flight" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal static class InFlightPayment
{
    internal const string FailureKey = "LastPaymentFailure";
    internal const string SessionsKey = "PaymentSessions";
    private const int MaxSessions = 10;

    /// <summary>
    /// Records that a payment session was opened. Anything known about an earlier session no longer applies.
    /// </summary>
    internal static void StartSession(Invoice invoice, string? providerAlias, string? sessionId)
    {
        BeginAttempt(invoice);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var session = SessionReference(providerAlias, sessionId);
        var sessions = ReadSessions(invoice);
        sessions.Remove(session);
        sessions.Add(session);
        invoice.ExtendedData[SessionsKey] = JsonSerializer.Serialize(sessions.TakeLast(MaxSessions));
    }

    /// <summary>
    /// Whether this order opened the session itself, so that it is no reference from somewhere else.
    /// </summary>
    internal static bool IsOwnSession(Invoice invoice, string? providerAlias, string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        ReadSessions(invoice).Contains(SessionReference(providerAlias, sessionId), StringComparer.Ordinal);

    /// <summary>
    /// Forgets an earlier failure, because the shopper is about to pay again with the session they have.
    /// </summary>
    /// <returns>True when the invoice changed.</returns>
    internal static bool BeginAttempt(Invoice invoice) => invoice.ExtendedData.Remove(FailureKey);

    /// <summary>
    /// Marks the invoice as having a payment in flight, unless the gateway already reported that this payment failed.
    /// </summary>
    /// <param name="invoice">The invoice being paid.</param>
    /// <param name="providerAlias">The gateway taking the payment.</param>
    /// <param name="transactionId">The gateway's reference, when it gave one.</param>
    /// <param name="attemptStartedUtc">When the attempt started. An earlier failure belongs to an earlier attempt.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>True when the payment is in flight.</returns>
    internal static bool TryMark(
        Invoice invoice,
        string? providerAlias,
        string? transactionId,
        DateTime? attemptStartedUtc,
        DateTime nowUtc)
    {
        if (ReadFailure(invoice) is { } failure &&
            (string.IsNullOrWhiteSpace(transactionId)
                ? IsSameProvider(failure.ProviderAlias, providerAlias) && failure.FailedUtc >= attemptStartedUtc
                : string.Equals(failure.TransactionId, transactionId, StringComparison.Ordinal)))
        {
            return false;
        }

        MarkOrContinue(invoice, providerAlias, transactionId, nowUtc);
        return true;
    }

    /// <summary>
    /// Hearing about the same payment again must not start the shopper's wait again.
    /// </summary>
    private static void MarkOrContinue(Invoice invoice, string? providerAlias, string? transactionId, DateTime nowUtc)
    {
        if (IsMarked(invoice) && PaymentAttempts.IsUnsettled(invoice))
        {
            return; // News about another payment must not end this
        }

        var knownTransactionId = Read(invoice, Constants.ExtendedDataKeys.PendingPaymentTransactionId);
        var initiatedUtc = IsAbout(invoice, providerAlias, transactionId)
            ? Read(invoice, Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc)
            : null;
        if (initiatedUtc == null)
        {
            Mark(invoice, providerAlias, transactionId, nowUtc);
            return;
        }

        Mark(invoice, providerAlias, string.IsNullOrWhiteSpace(transactionId) ? knownTransactionId : transactionId, nowUtc);
        invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = initiatedUtc;
    }

    /// <summary>
    /// Settles what a shopper coming back from the gateway means when the gateway itself gave no answer. A failure it
    /// reported since the session was opened is final. Otherwise the payment may still arrive.
    /// </summary>
    /// <returns>True when the payment is in flight, false when it is known to have failed.</returns>
    internal static bool ResolveReturn(Invoice invoice, string? providerAlias, DateTime nowUtc)
    {
        if (ReadFailure(invoice) is { } failure && IsSameProvider(failure.ProviderAlias, providerAlias))
        {
            ClearIfAbout(invoice, failure.ProviderAlias, failure.TransactionId);
            return invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
        }

        if (!invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc))
        {
            Mark(invoice, providerAlias, transactionId: null, nowUtc);
        }

        return true;
    }

    /// <summary>
    /// Records a final failure from the gateway and clears the in-flight state it settles. A failure of a session the
    /// shopper has since replaced says nothing about their newer payment, and neither does one that can be about another
    /// payment than the one nobody has a reference for.
    /// </summary>
    /// <param name="invoice">The invoice of the payment.</param>
    /// <param name="providerAlias">The gateway.</param>
    /// <param name="transactionId">The gateway's reference of the payment that failed.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <param name="attemptKey">The key of the payment that failed, when the gateway sent it back.</param>
    /// <param name="isPaymentEnded">The payment was cancelled, so nobody can try it again.</param>
    /// <param name="failedUtc">When it failed, if the gateway said so.</param>
    /// <returns>True when the invoice changed.</returns>
    internal static bool RecordFailure(
        Invoice invoice,
        string? providerAlias,
        string? transactionId,
        DateTime nowUtc,
        string? attemptKey = null,
        bool isPaymentEnded = false,
        DateTime? failedUtc = null)
    {
        if (!isPaymentEnded && PaymentAttempts.IsTriedAgain(invoice, failedUtc, attemptKey, transactionId))
        {
            return false;
        }

        var isKnown = PaymentAttempts.MarkFailed(invoice, attemptKey, transactionId);
        if (!isKnown && !string.IsNullOrWhiteSpace(transactionId) && PaymentAttempts.HasUnnamed(invoice, providerAlias))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(transactionId) &&
            ReadSessions(invoice).SkipLast(1).Contains(SessionReference(providerAlias, transactionId), StringComparer.Ordinal))
        {
            return (Read(invoice, Constants.ExtendedDataKeys.PendingPaymentTransactionId) == transactionId &&
                    ClearIfAbout(invoice, providerAlias, transactionId)) || isKnown;
        }

        if (!isKnown && CanBeOfAnEarlierSession(invoice, providerAlias, transactionId))
        {
            return NoteUnclearFailure(invoice, providerAlias, transactionId!);
        }

        invoice.ExtendedData[FailureKey] = JsonSerializer.Serialize(new Failure(nowUtc, providerAlias, transactionId));
        if (!isKnown || !PaymentAttempts.HasOpen(invoice) ||
            (!string.IsNullOrWhiteSpace(transactionId) && Read(invoice, Constants.ExtendedDataKeys.PendingPaymentTransactionId) == transactionId))
        {
            ClearIfAbout(invoice, providerAlias, transactionId);
        }

        return true;
    }

    /// <summary>
    /// Whether nobody can tell which payment failed: the shopper opened more than one session at this gateway, the
    /// payment they wait for has no reference, and the failure has one that is new.
    /// </summary>
    private static bool CanBeOfAnEarlierSession(Invoice invoice, string? providerAlias, string? transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId) ||
            !IsMarked(invoice) ||
            !IsSameProvider(GetProviderAlias(invoice), providerAlias) ||
            !string.IsNullOrWhiteSpace(Read(invoice, Constants.ExtendedDataKeys.PendingPaymentTransactionId)))
        {
            return false;
        }

        var sessions = ReadSessions(invoice);
        return sessions.Count(s => s.StartsWith(SessionReference(providerAlias, string.Empty), StringComparison.Ordinal)) > 1 &&
               !sessions.Contains(SessionReference(providerAlias, transactionId), StringComparer.Ordinal);
    }

    private static bool NoteUnclearFailure(Invoice invoice, string? providerAlias, string transactionId)
    {
        var text = $"{providerAlias} declined a payment ({transactionId.Trim()}) that can be an earlier attempt of the customer. " +
                   "Another payment is still being confirmed, so checkout asks the customer to wait for up to 15 minutes from its start.";
        if (invoice.Notes.Any(n => n.Description == text))
        {
            return false;
        }

        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "System",
            VisibleToCustomer = false,
            Description = text
        });
        return true;
    }

    internal static void Mark(Invoice invoice, string? providerAlias, string? transactionId, DateTime nowUtc)
    {
        Clear(invoice);
        invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = nowUtc.ToString("O");
        if (!string.IsNullOrWhiteSpace(providerAlias))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentProviderAlias] = providerAlias;
        }

        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentTransactionId] = transactionId;
        }
    }

    internal static bool IsMarked(Invoice invoice) =>
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);

    internal static void Clear(Invoice invoice)
    {
        invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
        invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.PendingPaymentProviderAlias);
        invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.PendingPaymentTransactionId);
    }

    /// <summary>
    /// Whether the payment has been in flight for at least <paramref name="age"/>.
    /// </summary>
    internal static bool IsOlderThan(Invoice invoice, TimeSpan age, DateTime nowUtc) =>
        !DateTime.TryParse(
            Read(invoice, Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var initiatedUtc) ||
        nowUtc - initiatedUtc >= age;

    internal static string? GetProviderAlias(Invoice invoice) =>
        Read(invoice, Constants.ExtendedDataKeys.PendingPaymentProviderAlias);

    /// <summary>
    /// Ends the wait for a payment that has arrived.
    /// </summary>
    internal static void End(Invoice invoice, string? providerAlias, string? transactionId) =>
        ClearIfAbout(invoice, providerAlias, transactionId);

    private static bool ClearIfAbout(Invoice invoice, string? providerAlias, string? transactionId)
    {
        if (!IsAbout(invoice, providerAlias, transactionId))
        {
            return false;
        }

        Clear(invoice);
        return true;
    }

    /// <summary>
    /// Whether the payment in flight can be the one described. A missing provider or reference matches any, except for a
    /// payment that must be settled first.
    /// </summary>
    private static bool IsAbout(Invoice invoice, string? providerAlias, string? transactionId)
    {
        if (!invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc) ||
            !IsSameProvider(GetProviderAlias(invoice), providerAlias))
        {
            return false;
        }

        var pendingTransactionId = Read(invoice, Constants.ExtendedDataKeys.PendingPaymentTransactionId);
        if (PaymentAttempts.IsUnsettled(invoice))
        {
            return !string.IsNullOrWhiteSpace(transactionId) && string.Equals(pendingTransactionId, transactionId, StringComparison.Ordinal);
        }

        return string.IsNullOrWhiteSpace(pendingTransactionId) ||
               string.IsNullOrWhiteSpace(transactionId) ||
               string.Equals(pendingTransactionId, transactionId, StringComparison.Ordinal);
    }

    private static bool IsSameProvider(string? first, string? second) =>
        string.IsNullOrWhiteSpace(first) ||
        string.IsNullOrWhiteSpace(second) ||
        string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string SessionReference(string? providerAlias, string sessionId) =>
        $"{providerAlias?.Trim().ToLowerInvariant()}:{sessionId.Trim()}";

    private static Failure? ReadFailure(Invoice invoice) => ReadJson<Failure>(invoice, FailureKey);

    private static List<string> ReadSessions(Invoice invoice) => ReadJson<List<string>>(invoice, SessionsKey) ?? [];

    private static string? Read(Invoice invoice, string key) =>
        invoice.ExtendedData.TryGetValue(key, out var value) ? value.UnwrapJsonElement()?.ToString() : null;

    private static T? ReadJson<T>(Invoice invoice, string key)
        where T : class
    {
        if (Read(invoice, key) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Failure(DateTime FailedUtc, string? ProviderAlias, string? TransactionId);
}
