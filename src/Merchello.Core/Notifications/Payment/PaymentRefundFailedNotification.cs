using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published after a gateway reported that a refund it had accepted did not reach the customer. The refund is already
/// saved as failed. What was done for it, for example a tax return, was done for nothing.
/// </summary>
public class PaymentRefundFailedNotification(
    Accounting.Models.Payment refundPayment,
    string? reason = null) : MerchelloNotification
{
    /// <summary>
    /// Gets the refund that failed.
    /// </summary>
    public Accounting.Models.Payment RefundPayment { get; } = refundPayment;

    /// <summary>
    /// Gets the amount that the customer did not get (positive value).
    /// </summary>
    public decimal RefundAmount => Math.Abs(RefundPayment.Amount);

    /// <summary>
    /// Gets why it failed, in the words of the gateway.
    /// </summary>
    public string? Reason { get; } = reason;
}
