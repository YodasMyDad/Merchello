namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request DTO for capturing an authorized payment.
/// </summary>
public class CapturePaymentDto
{
    /// <summary>
    /// Optional amount to capture (for partial capture). When omitted, captures the authorized amount, but no more than
    /// the order still owes.
    /// </summary>
    public decimal? Amount { get; set; }

    /// <summary>
    /// When true, records the capture locally without invoking the external payment provider
    /// (for captures already completed directly in the provider dashboard).
    /// </summary>
    public bool IsManualCapture { get; set; }

    /// <summary>
    /// Optional idempotency key.
    /// </summary>
    public string? IdempotencyKey { get; set; }
}
