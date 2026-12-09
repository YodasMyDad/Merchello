namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for voiding/releasing an authorized payment prior to capture.
/// </summary>
public class VoidPaymentParameters
{
    /// <summary>
    /// The authorized payment ID to void.
    /// </summary>
    public required Guid PaymentId { get; init; }

    /// <summary>
    /// Optional reason for voiding the authorization.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// When true, marks the authorization as voided locally without calling the payment provider API.
    /// </summary>
    public bool IsManualVoid { get; init; }

    /// <summary>
    /// When true (alongside <see cref="IsManualVoid"/>), permits voiding a captured gift-card split-tender
    /// payment row during checkout failure or abandonment compensation so the invoice returns to Unpaid
    /// rather than Refunded. Never permits voiding non-gift-card captured payments.
    /// </summary>
    public bool AllowCapturedGiftCardReversal { get; init; }
}
