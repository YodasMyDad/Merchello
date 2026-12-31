namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for reconciling an inbound payment failure or cancellation webhook from a payment provider.
/// </summary>
public class RecordPaymentFailureParameters
{
    /// <summary>
    /// Payment provider alias.
    /// </summary>
    public required string ProviderAlias { get; init; }

    /// <summary>
    /// Transaction ID reported by the provider.
    /// </summary>
    public string? TransactionId { get; init; }

    /// <summary>
    /// Optional original authorization/parent transaction ID reported by the provider
    /// (for example on PayPal PAYMENT.CAPTURE.DENIED or Buckaroo CancelAuthorize webhooks).
    /// </summary>
    public string? OriginalTransactionId { get; init; }

    /// <summary>
    /// Optional reference the gateway's webhooks use for this payment, when that is not <see cref="TransactionId"/>.
    /// A failure then never affects a payment with another reference.
    /// </summary>
    public string? GatewayReference { get; init; }

    /// <summary>
    /// Optional idempotency key the payment was made with, when the gateway sends it back. It names the payment exactly.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Invoice ID if included in the webhook metadata.
    /// </summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// True when the event is a cancellation/void rather than a payment decline/failure.
    /// </summary>
    public bool IsCancelled { get; init; }

    /// <summary>
    /// Optional amount reported by the provider.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// Optional ISO 4217 currency code.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Optional failure or cancellation reason.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Unique webhook event ID.
    /// </summary>
    public string? WebhookEventId { get; init; }

    /// <summary>
    /// Optional time at which the payment failed. The shopper can try a payment in the browser again, and older news must not
    /// end the new try.
    /// </summary>
    public DateTime? OccurredAtUtc { get; init; }
}
