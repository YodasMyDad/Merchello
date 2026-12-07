using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published when a chargeback/dispute is opened on a payment.
/// </summary>
public class PaymentDisputeOpenedNotification(
    Accounting.Models.Payment payment,
    string disputeId,
    string? reason = null,
    decimal? amount = null) : MerchelloNotification
{
    /// <summary>
    /// Gets the disputed payment.
    /// </summary>
    public Accounting.Models.Payment Payment { get; } = payment;

    /// <summary>
    /// Gets the provider dispute ID.
    /// </summary>
    public string DisputeId { get; } = disputeId;

    /// <summary>
    /// Gets the optional dispute reason.
    /// </summary>
    public string? Reason { get; } = reason;

    /// <summary>
    /// Gets the disputed amount if reported.
    /// </summary>
    public decimal? Amount { get; } = amount;
}
