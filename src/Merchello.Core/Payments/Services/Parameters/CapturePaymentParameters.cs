namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for capturing an authorized payment.
/// </summary>
public class CapturePaymentParameters
{
    /// <summary>
    /// The authorized payment ID to capture.
    /// </summary>
    public required Guid PaymentId { get; init; }

    /// <summary>
    /// Optional amount to capture. Null captures the authorized amount, but no more than the invoice still owes.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// When true, marks the payment as captured locally without calling the payment provider API.
    /// </summary>
    public bool IsManualCapture { get; init; }

    /// <summary>
    /// Optional idempotency key. The same key never captures twice, and goes to the gateway where that supports one.
    /// </summary>
    public string? IdempotencyKey { get; init; }
}
