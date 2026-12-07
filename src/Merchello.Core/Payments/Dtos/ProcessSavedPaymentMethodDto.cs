namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to process a payment using a saved payment method.
/// </summary>
public class ProcessSavedPaymentMethodDto
{
    /// <summary>
    /// Optional invoice ID to process payment for.
    /// When omitted or empty, Merchello creates or reuses an unpaid invoice from the active basket and checkout session.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// The saved payment method ID to use.
    /// </summary>
    public required Guid SavedPaymentMethodId { get; set; }

    /// <summary>
    /// Optional idempotency key to prevent duplicate charges.
    /// </summary>
    public string? IdempotencyKey { get; set; }
}
