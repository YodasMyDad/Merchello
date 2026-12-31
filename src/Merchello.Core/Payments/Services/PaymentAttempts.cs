using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The payment attempts of an invoice, kept in <see cref="Invoice.ExtendedData"/>, and the rules for what an answer or
/// event changes about them. Nothing else may decide what is known about an attempt.
/// </summary>
internal static class PaymentAttempts
{
    internal const string Key = "PaymentAttempts";
    private const int MaxClosedAttempts = 10;
    private const string DerivedKeyPrefix = "auto:";

    // Checkout sends the 3D Secure steps of a payment with the same key and one of these endings
    private static readonly string[] StepSuffixes = ["-3ds-device", "-3ds"];

    // "resource_missing" is Stripe's own code. The other built-in providers use "payment_not_found".
    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.OrdinalIgnoreCase) { "resource_missing", "payment_not_found", "invoice_mismatch" };

    /// <summary>
    /// The one identity of an attempt, before and after 3D Secure. The gateway still gets the key as it was sent.
    /// </summary>
    internal static string? GetKey(string? idempotencyKey)
    {
        var key = idempotencyKey?.Trim();
        var suffix = StepSuffixes.FirstOrDefault(s => key?.EndsWith(s, StringComparison.Ordinal) == true);
        return PaymentIdempotencyKeyHelper.Normalize(suffix == null ? key : key![..^suffix.Length]);
    }

    /// <summary>
    /// The identity of a payment that came without a key: the same session or token is the same payment.
    /// </summary>
    internal static string GetDerivedKey(string providerAlias, params string?[] parts) =>
        DerivedKeyPrefix + (parts.All(string.IsNullOrWhiteSpace)
            ? Guid.NewGuid().ToString("N")
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', [providerAlias, .. parts]))))[..32]);

    internal static PaymentAttempt? Find(Invoice invoice, string key) => Read(invoice).LastOrDefault(a => a.Key == key);

    internal static PaymentAttempt? FindNamed(Invoice invoice, IReadOnlyList<string?> references) =>
        Read(invoice).LastOrDefault(a => references.Any(a.IsNamed));

    /// <summary>
    /// Whether an attempt that is still open, or that was paid, has this gateway reference.
    /// </summary>
    internal static bool HasReference(Invoice invoice, string gatewayReference) =>
        Read(invoice).Any(a => a.IsNamed(gatewayReference));

    /// <summary>
    /// Whether staff must find out what became of a payment before anything else is charged.
    /// </summary>
    internal static bool IsUnsettled(Invoice invoice) => Read(invoice).Any(a => a.State == PaymentAttemptState.Unsettled);

    /// <summary>
    /// Whether a payment can still arrive that staff did not look up when they cancelled the invoice, and that the shopper
    /// has not been warned about.
    /// </summary>
    internal static bool HasUnresolved(Invoice invoice) =>
        Read(invoice).Any(a => a is { IsReleased: false, State: PaymentAttemptState.Sent or PaymentAttemptState.Unknown or PaymentAttemptState.Pending });

    /// <summary>
    /// Whether a payment of this invoice may be charged without the shopper having been warned about it.
    /// </summary>
    internal static bool HasOpen(Invoice invoice) => Read(invoice).Any(a => a is { MayBeCharged: true, IsReleased: false });

    /// <summary>
    /// As <see cref="HasOpen"/>, for a payment at any other provider than this one.
    /// </summary>
    internal static bool HasOpenElsewhere(Invoice invoice, string providerAlias) =>
        Read(invoice).Any(a => a is { MayBeCharged: true, IsReleased: false } &&
                               !string.Equals(a.ProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// As <see cref="HasOpen"/>, but also when the shopper was warned and pays again: the money can still come.
    /// </summary>
    internal static bool HasUnclear(Invoice invoice) => Read(invoice).Any(a => a.MayBeCharged);

    /// <summary>
    /// Whether the money of a payment can still come, or staff still have to find out about one.
    /// </summary>
    /// <param name="invoice">The invoice.</param>
    /// <param name="sinceUtc">A payment that was sent before this does not come any more.</param>
    internal static bool HasUnanswered(Invoice invoice, DateTime sinceUtc) =>
        Read(invoice).Any(a => a.State == PaymentAttemptState.Unsettled ? !invoice.IsCancelled : a.MayBeCharged && a.SentUtc >= sinceUtc);

    /// <summary>
    /// Whether another payment than the one with this key may still be charged without the shopper knowing. Staff looked up
    /// an unsettled one before they cancelled its invoice.
    /// </summary>
    internal static bool HasOtherOpen(IEnumerable<Invoice> invoices, string key) =>
        invoices
            .SelectMany(i => Read(i).Where(a => !i.IsCancelled || a.State != PaymentAttemptState.Unsettled))
            .Any(a => a.Key != key && a is { MayBeCharged: true, IsReleased: false });

    /// <summary>
    /// Keys that a retry must send again, so that the gateway is asked about the payment and not charged once more.
    /// </summary>
    internal static List<string> GetKeysInUse(IEnumerable<Invoice> invoices) =>
        invoices.SelectMany(Read).Where(a => a.KeepsItsKey && !a.IsServerKey).Select(a => a.Key).Distinct().ToList();

    /// <summary>
    /// Payments the shopper can still complete in the browser, next to the one with this key. Also after a decline: the
    /// same payment can be tried again, and the news of the first try can arrive while the second one runs.
    /// </summary>
    internal static List<PaymentAttempt> GetOpenInBrowser(IEnumerable<Invoice> invoices, string key) =>
        invoices
            .SelectMany(Read)
            .Where(a => a.Key != key &&
                        a is { State: PaymentAttemptState.NeedsAction or PaymentAttemptState.Failed, IsOpenInBrowser: true } &&
                        !string.IsNullOrWhiteSpace(a.TransactionId))
            .ToList();

    internal static void Save(Invoice invoice, PaymentAttempt attempt)
    {
        var attempts = Read(invoice);
        attempts.RemoveAll(a => a.Key == attempt.Key);
        attempts.Add(attempt);
        Write(invoice, attempts);
    }

    internal static void Remove(Invoice invoice, string key)
    {
        var attempts = Read(invoice);
        if (attempts.RemoveAll(a => a.Key == key) > 0)
        {
            Write(invoice, attempts);
        }
    }

    /// <summary>
    /// The shopper was warned that the open payments could still go through, and pays again.
    /// </summary>
    internal static void Release(Invoice invoice) =>
        Update(invoice, a => a.MayBeCharged, a => a with { IsReleased = true });

    /// <summary>
    /// The money of an attempt arrived.
    /// </summary>
    /// <param name="invoice">The invoice of the attempt.</param>
    /// <param name="key">The key of the attempt, when it is known.</param>
    /// <param name="references">The gateway's IDs of the payment.</param>
    /// <returns>True when the attempt is known.</returns>
    internal static bool MarkPaid(Invoice invoice, string? key, params string?[] references) =>
        Update(invoice, a => a.Key == key || references.Any(a.IsNamed), a => a with { State = PaymentAttemptState.Paid });

    /// <summary>
    /// Staff looked up the payment they were asked to settle, and recorded it.
    /// </summary>
    internal static bool MarkSettledByPayment(Invoice invoice, Guid paymentId) =>
        Update(
            invoice,
            a => a.State == PaymentAttemptState.Unsettled,
            a => a with { State = PaymentAttemptState.Paid, RecordedPaymentId = paymentId });

    /// <summary>Whether staff recorded this payment for unmatched money.</summary>
    internal static bool IsUnmatchedMoney(Invoice invoice, Guid? paymentId) =>
        paymentId != null && Read(invoice).Any(a => a.RecordedPaymentId == paymentId);

    /// <summary>
    /// The payments without the unmatched money that staff recorded and gave back in full. That was never a payment for the
    /// order, so the customer can still pay. An order whose own payment was refunded stays refunded.
    /// </summary>
    internal static IReadOnlyCollection<Payment> WithoutReturnedUnmatched(Invoice invoice, IReadOnlyCollection<Payment> payments)
    {
        var returned = Read(invoice)
            .Select(a => payments.FirstOrDefault(p => p.Id == a.RecordedPaymentId))
            .OfType<Payment>()
            .Where(p => p.Amount > 0m && GetRefunds(p.Id).Sum(r => Math.Abs(r.Amount)) >= p.Amount)
            .Select(p => p.Id)
            .ToHashSet();
        return returned.Count == 0
            ? payments
            : payments.Where(p => !returned.Contains(p.Id) && !(IsRefund(p) && returned.Contains(p.ParentPaymentId ?? Guid.Empty))).ToList();

        static bool IsRefund(Payment payment) => payment.PaymentType is PaymentType.Refund or PaymentType.PartialRefund;

        IEnumerable<Payment> GetRefunds(Guid paymentId) =>
            payments.Where(p => p.PaymentSuccess && p.ParentPaymentId == paymentId && IsRefund(p));
    }

    /// <summary>
    /// Whether the shopper may be paying again in the browser with a payment that was declined before. Only a decline from
    /// after the last time the browser was allowed to pay is about that try. When the time is not known, it is still open.
    /// </summary>
    internal static bool IsTriedAgain(Invoice invoice, DateTime? failedUtc, string? key, params string?[] references) =>
        Read(invoice).Any(a => a is { State: PaymentAttemptState.NeedsAction, IsOpenInBrowser: true } &&
                               (a.Key == key || references.Any(a.IsNamed)) &&
                               !(failedUtc > a.SentUtc));

    /// <summary>
    /// The gateway reported that an attempt failed. A payment that has arrived can only be refunded.
    /// </summary>
    /// <returns>True when the attempt is known.</returns>
    internal static bool MarkFailed(Invoice invoice, string? key, params string?[] references) =>
        Update(
            invoice,
            a => a.State != PaymentAttemptState.Paid && (a.Key == key || references.Any(a.IsNamed)),
            a => a with { State = PaymentAttemptState.Failed });

    /// <summary>
    /// Whether a payment may be charged that nothing has named yet. News about an unknown payment is then not taken for
    /// news about that one.
    /// </summary>
    internal static bool HasUnnamed(Invoice invoice, string? providerAlias) =>
        Read(invoice).Any(a => a is { MayBeCharged: true, GatewayReference: null, TransactionId: null } &&
                               !a.IsServerKey &&
                               (string.IsNullOrWhiteSpace(providerAlias) ||
                                string.Equals(a.ProviderAlias, providerAlias.Trim(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Whether the gateway says that it does not know the payment it was asked about, or that another order made it.
    /// </summary>
    internal static bool IsNotFound(PaymentResult answer) =>
        answer is { Success: false, IsDefinitive: false, IsTransientFailure: false } && NotFoundCodes.Contains(answer.ErrorCode ?? string.Empty);

    /// <summary>
    /// What an answer from the gateway really says about the attempt. Once nobody knows whether the shopper was charged,
    /// an error does not change that: it can be about the retry itself. Only an answer about that very payment does.
    /// </summary>
    /// <param name="before">What was known when the gateway was asked, or null for a new attempt.</param>
    /// <param name="now">What is known now. An event can have arrived while the gateway was asked.</param>
    /// <param name="answer">What the provider made of the gateway's answer.</param>
    internal static PaymentResult Interpret(PaymentAttempt? before, PaymentAttempt? now, PaymentResult answer)
    {
        if (answer.WasNotSent)
        {
            return answer;
        }

        // A gateway repeats its first answer for a known key, so "pending" can be old news
        if (answer.Status == PaymentResultStatus.Pending && answer.Success &&
            (now ?? before) is { State: PaymentAttemptState.Failed } failed &&
            (failed.IsNamed(answer.TransactionId) || failed.IsNamed(answer.GatewayReference)))
        {
            return CreateFailure(answer);
        }

        if (answer.Success || answer.Status == PaymentResultStatus.RequiresAction)
        {
            return answer;
        }

        if (answer.IsTransientFailure)
        {
            return now is { State: PaymentAttemptState.Failed } || ((now ?? before) is { IsSettledByStaff: true } && answer.NeedsSettlement)
                ? CreateFailure(answer)
                : answer;
        }

        return before is { MayBeCharged: true } or { State: PaymentAttemptState.NeedsAction, IsOpenInBrowser: true } && !answer.IsDefinitive
            ? new PaymentResult
            {
                Success = false,
                Status = PaymentResultStatus.Failed,
                ErrorMessage = answer.ErrorMessage,
                ErrorCode = answer.ErrorCode,
                TransactionId = answer.TransactionId,
                GatewayReference = answer.GatewayReference,
                IsTransientFailure = true
            }
            : answer;
    }

    /// <summary>
    /// What the attempt becomes after an answer.
    /// </summary>
    /// <param name="attempt">The attempt as it is now.</param>
    /// <param name="before">What was known when the gateway was asked, or null for a new attempt.</param>
    /// <param name="answer">What the answer really says. See <see cref="Interpret"/>.</param>
    /// <param name="isRefusedRetry">The gateway only refused the retry, so it was not asked about the payment.</param>
    internal static PaymentAttempt Apply(PaymentAttempt attempt, PaymentAttempt? before, PaymentResult answer, bool isRefusedRetry)
    {
        if (attempt.State == PaymentAttemptState.Paid)
        {
            return attempt; // An event was faster
        }

        var state = answer switch
        {
            { Status: PaymentResultStatus.RequiresAction } => PaymentAttemptState.NeedsAction,
            { Success: true, Status: PaymentResultStatus.Pending } => PaymentAttemptState.Pending,
            { Success: true } => PaymentAttemptState.Paid,
            { IsTransientFailure: false } => PaymentAttemptState.Failed,
            { NeedsSettlement: true } => PaymentAttemptState.Unsettled,
            _ => before?.State == PaymentAttemptState.Unsettled ? PaymentAttemptState.Unsettled : PaymentAttemptState.Unknown
        };
        var isUnclear = state is PaymentAttemptState.Unknown or PaymentAttemptState.Unsettled;
        return attempt with
        {
            State = state,
            GatewayReference = Clean(answer.GatewayReference) ?? attempt.GatewayReference,
            TransactionId = Clean(answer.TransactionId) ?? attempt.TransactionId,
            UnclearAnswers = attempt.UnclearAnswers + (isUnclear && !isRefusedRetry ? 1 : 0),
            RefusedRetries = attempt.RefusedRetries + (isUnclear && isRefusedRetry ? 1 : 0),
            // Without this the shopper's next step goes through the server, which refuses it once something else was charged
            IsOpenInBrowser = state == PaymentAttemptState.NeedsAction && !string.IsNullOrWhiteSpace(answer.ActionRequired?.ClientSecret)
        };
    }

    internal static PaymentResult CreateFailure(PaymentResult? answer = null) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = "Your earlier payment didn't go through, and you haven't been charged now. Please try again.",
        ErrorCode = "earlier_payment_failed",
        TransactionId = answer?.TransactionId,
        GatewayReference = answer?.GatewayReference,
        IsDefinitive = true
    };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool Update(Invoice invoice, Func<PaymentAttempt, bool> isMatch, Func<PaymentAttempt, PaymentAttempt> change)
    {
        var attempts = Read(invoice);
        if (!attempts.Any(isMatch))
        {
            return false;
        }

        Write(invoice, attempts.Select(a => isMatch(a) ? change(a) : a).ToList());
        return true;
    }

    private static List<PaymentAttempt> Read(Invoice invoice) =>
        StoredAttempts.Read(invoice, Key, () => new PaymentAttempt
        {
            Key = "unreadable",
            ProviderAlias = string.Empty,
            GatewayInvoiceId = invoice.Id,
            State = PaymentAttemptState.Unsettled,
            SentUtc = invoice.DateUpdated,
            IsServerKey = true
        });

    private static void Write(Invoice invoice, List<PaymentAttempt> attempts)
    {
        var closed = attempts.Where(a => !a.MayBeCharged).SkipLast(MaxClosedAttempts).ToHashSet();
        invoice.ExtendedData[Key] = JsonSerializer.Serialize(attempts.Where(a => !closed.Contains(a)));
    }
}
