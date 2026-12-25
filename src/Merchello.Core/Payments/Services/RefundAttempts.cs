using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The refunds of an invoice that were sent to a gateway, kept in <see cref="Invoice.ExtendedData"/>.
/// </summary>
internal static class RefundAttempts
{
    internal const string Key = "PaymentRefundAttempts";

    /// <summary>
    /// How long a refund without a clear answer may be sent again with the same key. Of the gateways that recognise a key,
    /// Mollie forgets it first: after an hour.
    /// </summary>
    internal static readonly TimeSpan SendAgainWindow = TimeSpan.FromMinutes(55);

    /// <summary>
    /// Longer than <see cref="GatewayCallBudget"/> lets a request take. After this the server that sent it is gone.
    /// </summary>
    private static readonly TimeSpan SentTimeout = TimeSpan.FromMinutes(2);

    private const int MaxHistory = 100;

    internal static List<RefundAttempt> GetAll(Invoice? invoice) => invoice == null ? [] : Read(invoice);

    /// <summary>
    /// The refunds that may have been made and are not on record, so their amounts have to be added to the recorded ones.
    /// </summary>
    internal static List<RefundAttempt> GetOpen(Invoice? invoice) =>
        GetAll(invoice).Where(a => a.State == RefundAttemptState.Open).ToList();

    /// <summary>
    /// The refunds that staff have to answer, also those that are on record already.
    /// </summary>
    internal static List<RefundAttempt> GetUnanswered(Invoice? invoice) =>
        GetAll(invoice).Where(a => a.State is RefundAttemptState.Open or RefundAttemptState.Questioned).ToList();

    /// <summary>
    /// The refunds that still count towards the limit of this user, although staff stated that they were not made. The user
    /// could otherwise go over the limit with a wrong statement.
    /// </summary>
    internal static IEnumerable<RefundAttempt> GetStatedNotMade(Invoice? invoice, Guid startedBy) =>
        GetAll(invoice).Where(a => a.State == RefundAttemptState.StatedNotMade && a.StartedBy == startedBy);

    internal static bool IsRecordedWithoutReference(RefundAttempt attempt) =>
        attempt is { State: RefundAttemptState.RecordedByStaff or RefundAttemptState.Questioned, GatewayReference: null };

    /// <summary>
    /// The refund that was sent with this key and is over: the gateway did not make it, or staff said so. The key belongs to
    /// it for good, because a gateway that recognises the key gives its first answer again.
    /// </summary>
    internal static RefundAttempt? FindEnded(Invoice? invoice, string key) =>
        GetAll(invoice).LastOrDefault(a => a.State is RefundAttemptState.Refused or RefundAttemptState.StatedNotMade && a.Key == key);

    /// <summary>
    /// What the gateway reported last about the refund with this ID, when that could not be saved on the refund itself.
    /// </summary>
    internal static RefundAttempt? FindReport(Invoice? invoice, string? reference) =>
        GetAll(invoice).FirstOrDefault(a => a.State == RefundAttemptState.ReportedEvent && a.GatewayReference == reference);

    internal static bool IsKnownEvent(Invoice? invoice, string? reference, string? eventId) =>
        !string.IsNullOrWhiteSpace(eventId) && FindReport(invoice, reference)?.EventIds?.Contains(eventId) == true;

    /// <summary>
    /// Remembers what the gateway reported last about a refund.
    /// </summary>
    internal static void SaveReport(Invoice invoice, RefundAttempt report, string? eventId)
    {
        var before = FindReport(invoice, report.GatewayReference);
        List<string> eventIds = before?.EventIds ?? [];
        if (!string.IsNullOrWhiteSpace(eventId) && !eventIds.Contains(eventId))
        {
            eventIds.Add(eventId);
        }

        Save(invoice, report with { Id = before?.Id ?? report.Id, State = RefundAttemptState.ReportedEvent, EventIds = eventIds });
    }

    /// <summary>
    /// The open refund that staff record by hand. A refund of a return is only meant when its key is given: the answer about
    /// it belongs on the return.
    /// </summary>
    internal static RefundAttempt? FindRecordedByHand(Invoice? invoice, Guid paymentId, decimal amount, string? key, DateTime nowUtc) =>
        GetOpen(invoice)
            .Where(a => a.PaymentId == paymentId && !IsBeingSent(a, nowUtc))
            .FirstOrDefault(a => key != null && a.Key == key || a.Amount == amount && !IsReturnRefund(a.Key) && !IsReturnRefund(key));

    internal static bool IsBeingSent(RefundAttempt attempt, DateTime nowUtc) =>
        attempt is { State: RefundAttemptState.Open, IsUnknown: false } && nowUtc - attempt.SentUtc < SentTimeout;

    /// <summary>
    /// Whether the gateway still recognises the same request, and so does not pay twice when it gets it again.
    /// </summary>
    internal static bool CanSendAgain(RefundAttempt attempt, bool supportsRefundIdempotency, DateTime nowUtc) =>
        supportsRefundIdempotency &&
        attempt.State == RefundAttemptState.Open &&
        attempt.Reason != null &&
        !IsBeingSent(attempt, nowUtc) &&
        nowUtc - attempt.StartedUtc < SendAgainWindow;

    /// <summary>
    /// An open refund that has to be cleared up before this one: they can be the same refund, asked for a second time.
    /// Returns keep their own refunds apart, so one return does not wait for another.
    /// </summary>
    internal static RefundAttempt? FindBlocker(Invoice? invoice, string? key) =>
        GetUnanswered(invoice).FirstOrDefault(a => a.Key != key && !(IsReturnRefund(a.Key) && IsReturnRefund(key)));

    internal static bool IsReturnRefund(string? key) =>
        key?.StartsWith(ReturnRefundPlans.KeyPrefix, StringComparison.OrdinalIgnoreCase) == true;

    internal static void Save(Invoice invoice, RefundAttempt attempt)
    {
        var attempts = Read(invoice);
        attempts.RemoveAll(a => a.Id == attempt.Id);
        attempts.Add(attempt);
        Write(invoice, attempts);
    }

    /// <summary>
    /// The refund is on record now and the gateway made it.
    /// </summary>
    internal static void MarkMade(Invoice invoice, RefundAttempt attempt, Payment refund)
    {
        if (attempt.State != RefundAttemptState.Questioned && FindOf(invoice, refund.Id) is { State: RefundAttemptState.Questioned } questioned)
        {
            // An answer that comes late must not take the question back
            if (questioned.Id != attempt.Id)
            {
                Remove(invoice, attempt.Id);
            }

            return;
        }

        if (attempt.StartedBy == null || !refund.PaymentSuccess)
        {
            Remove(invoice, attempt.Id);
            return;
        }

        Save(invoice, attempt with { State = RefundAttemptState.Made, RefundId = refund.Id, GatewayReference = GetReference(refund) });
    }

    /// <summary>
    /// The refund on record did not reach the customer. Refund limits count a refund that is neither made nor voided as one
    /// that is on its way, so it is voided.
    /// </summary>
    internal static void MarkNotMade(Payment refund)
    {
        refund.PaymentSuccess = false;
        refund.CaptureStatus = PaymentCaptureStatus.Voided;
    }

    /// <summary>
    /// Asks staff about a refund on record. It keeps counting as refunded until they answer.
    /// </summary>
    internal static void Question(Invoice invoice, Payment refund)
    {
        var known = FindOf(invoice, refund.Id);
        Save(invoice, new RefundAttempt
        {
            Id = known?.Id ?? GuidExtensions.NewSequentialGuid,
            PaymentId = refund.ParentPaymentId ?? Guid.Empty,
            Key = known?.Key ?? refund.IdempotencyKey ?? $"refund-{refund.Id:N}",
            Amount = Math.Abs(refund.Amount),
            StartedUtc = known?.StartedUtc ?? refund.DateCreated,
            SentUtc = known?.SentUtc ?? refund.DateCreated,
            IsUnknown = true,
            State = RefundAttemptState.Questioned,
            RefundId = refund.Id,
            StartedBy = known?.StartedBy,
            GatewayReference = known is { State: RefundAttemptState.RecordedByStaff } ? null : GetReference(refund)
        });
    }

    /// <summary>
    /// Staff answered that a refund on record was made. Until the gateway reports it with its ID, that ID is unknown.
    /// </summary>
    internal static void Confirm(Invoice invoice, RefundAttempt attempt, Payment refund)
    {
        if (attempt.GatewayReference == null)
        {
            Save(invoice, attempt with { State = RefundAttemptState.RecordedByStaff });
            return;
        }

        MarkMade(invoice, attempt, refund);
    }

    /// <summary>
    /// The attempt that belongs to a refund on record.
    /// </summary>
    internal static RefundAttempt? FindOf(Invoice invoice, Guid refundId) =>
        GetAll(invoice).FirstOrDefault(a => a.RefundId == refundId);

    private static string? GetReference(Payment refund) =>
        RefundTransactionIds.IsMadeUp(refund.TransactionId) ? null : refund.TransactionId;

    internal static void Remove(Invoice invoice, Guid id)
    {
        var attempts = Read(invoice);
        if (attempts.RemoveAll(a => a.Id == id) > 0)
        {
            Write(invoice, attempts);
        }
    }

    /// <summary>
    /// Removes what staff typed. The rest stays: without it the same money could be refunded twice.
    /// </summary>
    internal static void RemovePersonalData(Invoice invoice)
    {
        var attempts = Read(invoice);
        if (attempts.Count > 0)
        {
            Write(invoice, attempts.Select(a => a with { Reason = null }).ToList());
        }
    }

    private static List<RefundAttempt> Read(Invoice invoice)
    {
        if (!invoice.ExtendedData.TryGetValue(Key, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        // Unreadable data must not look like "nothing was sent"
        return JsonSerializer.Deserialize<List<RefundAttempt>>(json) ?? [];
    }

    private static void Write(Invoice invoice, List<RefundAttempt> attempts)
    {
        if (attempts.Count == 0)
        {
            invoice.ExtendedData.Remove(Key);
            return;
        }

        // What is not answered, or counts towards a limit, is never dropped
        var old = attempts
            .Where(a => a.State is not (RefundAttemptState.Open or RefundAttemptState.Questioned or RefundAttemptState.StatedNotMade))
            .SkipLast(MaxHistory)
            .ToHashSet();

        // Only a refund that can be sent again needs its reason
        invoice.ExtendedData[Key] = JsonSerializer.Serialize(attempts
            .Where(a => !old.Contains(a))
            .Select(a => a.State == RefundAttemptState.Open ? a : a with { Reason = null }));
    }
}
