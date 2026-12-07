namespace Merchello.Core.Payments.Models;

/// <summary>
/// Capture lifecycle state for a payment transaction.
/// </summary>
public enum PaymentCaptureStatus
{
    /// <summary>
    /// Funds have been captured/settled (default for standard immediate-capture payments).
    /// </summary>
    Captured = 0,

    /// <summary>
    /// Funds have been authorized (held) by the payment gateway and await manual capture or void.
    /// </summary>
    Authorized = 10,

    /// <summary>
    /// A previously authorized payment was voided/released before capture.
    /// </summary>
    Voided = 20
}
