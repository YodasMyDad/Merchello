using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published before an authorized payment is voided/released.
/// Handlers can cancel the void operation.
/// </summary>
public class PaymentVoidingNotification(
    Accounting.Models.Payment payment,
    string? reason = null) : MerchelloSimpleCancelableNotification
{
    /// <summary>
    /// Gets the authorized payment being voided.
    /// </summary>
    public Accounting.Models.Payment Payment { get; } = payment;

    /// <summary>
    /// Gets the optional void reason.
    /// </summary>
    public string? Reason { get; } = reason;
}
