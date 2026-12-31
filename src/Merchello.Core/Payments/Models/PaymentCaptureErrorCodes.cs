namespace Merchello.Core.Payments.Models;

/// <summary>
/// Values of <see cref="PaymentCaptureResult.ErrorCode"/> that Merchello acts on.
/// </summary>
public static class PaymentCaptureErrorCodes
{
    /// <summary>
    /// The gateway may have captured the money, but gave no clear answer. Merchello asks it before anything is captured again.
    /// </summary>
    public const string OutcomeUnknown = "capture_outcome_unknown";
}
