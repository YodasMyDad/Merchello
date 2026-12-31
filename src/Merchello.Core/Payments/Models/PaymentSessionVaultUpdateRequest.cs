namespace Merchello.Core.Payments.Models;

/// <summary>
/// Request to change the "save this payment method" choice on an existing payment session.
/// </summary>
public class PaymentSessionVaultUpdateRequest
{
    /// <summary>
    /// The invoice the session was created for. Providers verify the session belongs to it.
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// The provider's session identifier (e.g. a Stripe PaymentIntent id).
    /// </summary>
    public required string SessionId { get; init; }

    /// <summary>
    /// The payment method alias the session was created for.
    /// </summary>
    public string? MethodAlias { get; init; }

    /// <summary>
    /// Whether the payment method should be saved for future purchases.
    /// </summary>
    public bool SavePaymentMethod { get; init; }

    /// <summary>
    /// The Merchello customer the payment method would be saved for, or the invoice ID when it is for this order only.
    /// </summary>
    public Guid? CustomerId { get; init; }

    /// <summary>
    /// The customer's email address.
    /// </summary>
    public string? CustomerEmail { get; init; }

    /// <summary>
    /// The customer's name.
    /// </summary>
    public string? CustomerName { get; init; }
}
