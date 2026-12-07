using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published before an authorized payment is captured (full or partial).
/// Handlers can cancel the capture operation.
/// </summary>
public class PaymentCapturingNotification(
    Accounting.Models.Payment payment,
    decimal captureAmount) : MerchelloSimpleCancelableNotification
{
    /// <summary>
    /// Gets the authorized payment being captured.
    /// </summary>
    public Accounting.Models.Payment Payment { get; } = payment;

    /// <summary>
    /// Gets the amount requested for capture.
    /// </summary>
    public decimal CaptureAmount { get; } = captureAmount;
}
