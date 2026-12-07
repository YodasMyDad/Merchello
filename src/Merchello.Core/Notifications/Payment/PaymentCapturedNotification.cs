using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published after an authorized payment has been captured.
/// </summary>
public class PaymentCapturedNotification(
    Accounting.Models.Payment payment,
    decimal capturedAmount) : MerchelloNotification
{
    /// <summary>
    /// Gets the captured payment.
    /// </summary>
    public Accounting.Models.Payment Payment { get; } = payment;

    /// <summary>
    /// Gets the amount that was captured.
    /// </summary>
    public decimal CapturedAmount { get; } = capturedAmount;
}
