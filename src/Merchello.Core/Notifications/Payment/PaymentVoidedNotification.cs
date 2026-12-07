using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published after an authorized payment has been voided/released.
/// </summary>
public class PaymentVoidedNotification(
    Accounting.Models.Payment payment,
    string? reason = null) : MerchelloNotification
{
    /// <summary>
    /// Gets the voided payment.
    /// </summary>
    public Accounting.Models.Payment Payment { get; } = payment;

    /// <summary>
    /// Gets the optional void reason.
    /// </summary>
    public string? Reason { get; } = reason;
}
