using System.Diagnostics.CodeAnalysis;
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

    /// <summary>
    /// Gets the currency of <see cref="Amount"/>: the one that the gateway reported, or else that of the payment.
    /// </summary>
    [AllowNull]
    public string CurrencyCode
    {
        get => Amount.HasValue && !string.IsNullOrWhiteSpace(field) ? field : Payment.CurrencyCode;
        init => field = value?.Trim().ToUpperInvariant();
    }
}
