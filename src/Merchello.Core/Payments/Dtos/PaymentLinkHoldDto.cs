using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Why no payment link can be made: a payment may still come through, or already has.
/// </summary>
public class PaymentLinkHoldDto
{
    /// <summary>
    /// Identifies the payments behind this hold. Send it back to allow another payment.
    /// </summary>
    public string HoldId { get; init; } = string.Empty;

    /// <summary>
    /// What is wrong.
    /// </summary>
    public PaymentLinkHoldReason Reason { get; init; }

    /// <summary>
    /// The payment provider of the payment.
    /// </summary>
    public string? ProviderAlias { get; init; }

    /// <summary>
    /// The invoice number the payment belongs to.
    /// </summary>
    public string? InvoiceNumber { get; init; }

    /// <summary>
    /// The explanation in English.
    /// </summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// Whether staff may allow another payment.
    /// </summary>
    public bool CanAllowAnotherPayment { get; init; }
}
