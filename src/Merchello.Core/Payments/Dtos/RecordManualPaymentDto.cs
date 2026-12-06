using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to record a manual/offline payment
/// </summary>
public class RecordManualPaymentDto
{
    /// <summary>
    /// Payment amount (supports 0-, 2-, and 3-decimal ISO 4217 currencies; currency-rounded minimum validated in PaymentService)
    /// </summary>
    [Range(0.0001, (double)decimal.MaxValue, ErrorMessage = "Amount must be greater than zero.")]
    public decimal Amount { get; set; }

    /// <summary>
    /// Payment method description (e.g., "Cash", "Check", "Bank Transfer")
    /// </summary>
    public required string PaymentMethod { get; set; }

    /// <summary>
    /// Optional payment reference (e.g., check number, wire reference)
    /// </summary>
    [StringLength(200)]
    public string? Reference { get; set; }

    /// <summary>
    /// Optional date payment was received (defaults to current UTC time)
    /// </summary>
    public DateTime? DateReceived { get; set; }

    /// <summary>
    /// Optional description/notes
    /// </summary>
    [StringLength(500)]
    public string? Description { get; set; }

    /// <summary>
    /// Optional idempotency key to prevent duplicate manual payments
    /// </summary>
    [StringLength(128)]
    public string? IdempotencyKey { get; set; }
}
