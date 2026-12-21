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
}
