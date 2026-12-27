using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published when a chargeback/dispute on a payment is resolved/closed.
/// </summary>
public class PaymentDisputeResolvedNotification(
    Accounting.Models.Payment payment,
    string disputeId,
    string? outcome = null,
    decimal? amount = null) : MerchelloNotification
{
    /// <summary>
    /// Gets the payment whose dispute was resolved.
    /// </summary>
    public Accounting.Models.Payment Payment { get; } = payment;

    /// <summary>
    /// Gets the provider dispute ID.
    /// </summary>
    public string DisputeId { get; } = disputeId;

    /// <summary>
    /// Gets the provider resolution outcome (e.g., "won", "lost").
    /// </summary>
    public string? Outcome { get; } = outcome;

    /// <summary>
    /// Gets the disputed amount if reported.
    /// </summary>
    public decimal? Amount { get; } = amount;

    /// <summary>
    /// The chargeback that was taken back, when the dispute was won after it had been lost. It is kept with
    /// <c>PaymentSuccess = false</c>, so it no longer counts.
    /// </summary>
    public Accounting.Models.Payment? ReversedChargeback { get; init; }

    /// <summary>
    /// Previous dispute status before this resolution (e.g., "open", "lost", "resolved_unknown").
    /// </summary>
    public string? PreviousStatus { get; init; }
}
