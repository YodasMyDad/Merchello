using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Which refund of ours a gateway means when it reports a refund as made.
/// </summary>
internal sealed record RefundReportMatch
{
    /// <summary>The refund that is meant, or null when it is another one that we did not know of.</summary>
    public RefundAttempt? Attempt { get; init; }

    /// <summary>
    /// The refunds that it can be, when that is not sure. They count as refunded already, and staff have to look.
    /// </summary>
    public IReadOnlyList<RefundAttempt> Possible { get; init; } = [];

    /// <summary>
    /// Staff stated that a refund of this amount was not made, and it is not sure which one is meant.
    /// </summary>
    public bool IsStatedNotMade { get; init; }

    /// <summary>
    /// The gateway's ID decides. The amount alone decides only when a single refund has it, because the event can be late
    /// and about an earlier refund that failed.
    /// </summary>
    /// <param name="invoice">The invoice.</param>
    /// <param name="paymentId">The refunded payment.</param>
    /// <param name="amount">The amount that the gateway reports.</param>
    /// <param name="reference">The gateway's ID of the refund, or null.</param>
    /// <param name="recordedReferences">The gateway's IDs of the refunds on record.</param>
    /// <param name="isOnRecordIncluded">
    /// False when the amount is what the gateway has refunded beyond the refunds on record, so those cannot be meant.
    /// </param>
    internal static RefundReportMatch Find(
        Invoice? invoice,
        Guid paymentId,
        decimal amount,
        string? reference,
        IReadOnlySet<string> recordedReferences,
        bool isOnRecordIncluded)
    {
        var all = RefundAttempts.GetAll(invoice).Where(a => a.PaymentId == paymentId).ToList();
        var attempts = all.Where(a => a.State != RefundAttemptState.ReportedEvent).ToList();
        if (!string.IsNullOrWhiteSpace(reference) && attempts.FirstOrDefault(a => a.GatewayReference == reference) is { } known)
        {
            return new RefundReportMatch { Attempt = known };
        }

        var sameAmount = attempts.Where(a => a.GatewayReference == null && a.Amount == amount).ToList();
        var counted = sameAmount.Where(a => a.State == RefundAttemptState.Open || isOnRecordIncluded && RefundAttempts.IsRecordedWithoutReference(a)).ToList();
        var stated = sameAmount.Where(a => a.State == RefundAttemptState.StatedNotMade).ToList();
        if (counted.Count + stated.Count <= 1)
        {
            return new RefundReportMatch { Attempt = counted.Concat(stated).FirstOrDefault() };
        }

        // Each report is a refund of its own. When there are more of them than refunds that count, this one does not count yet.
        var otherReports = all.Count(a =>
            a is { State: RefundAttemptState.ReportedEvent, IsReportedMade: true, GatewayReference: { } other } &&
            a.Amount == amount && other != reference && !recordedReferences.Contains(other));
        return otherReports >= counted.Count ? new RefundReportMatch { IsStatedNotMade = stated.Count > 0 } : new RefundReportMatch { Possible = counted };
    }
}
