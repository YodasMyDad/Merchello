namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for reconciling an inbound dispute/chargeback webhook from a payment provider.
/// </summary>
public class RecordPaymentDisputeParameters
{
    /// <summary>
    /// Payment provider alias (e.g., "stripe", "braintree", "worldpay").
    /// </summary>
    public required string ProviderAlias { get; init; }

    /// <summary>
    /// Dispute identifier reported by the provider.
    /// </summary>
    public required string DisputeId { get; init; }

    /// <summary>
    /// True when the gateway does not say which dispute of the payment this is about, see
    /// <see cref="Models.WebhookProcessingResult.IsUnnamedDispute"/>. The payment then has one dispute at a time.
    /// </summary>
    public bool IsUnnamedDispute { get; init; }

    /// <summary>
    /// Original payment transaction ID (e.g., PaymentIntent ID, Braintree Transaction ID).
    /// </summary>
    public string? OriginalTransactionId { get; init; }

    /// <summary>
    /// Optional ordered fallback original payment transaction IDs (e.g., Stripe <c>ch_*</c> or legacy renewal <c>in_*</c>).
    /// </summary>
    public IReadOnlyList<string>? FallbackOriginalTransactionIds { get; init; }

    /// <summary>
    /// Optional invoice ID when available in webhook metadata.
    /// </summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// Why the gateway could not say which order this is about. When no payment is found, this is returned as an error
    /// instead of a warning, so that the gateway sends the webhook again.
    /// </summary>
    public string? OrderLookupError { get; init; }

    /// <summary>
    /// True when the dispute is resolved/closed; false when newly opened.
    /// </summary>
    public bool IsResolved { get; init; }

    /// <summary>
    /// Disputed amount (if reported).
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// ISO 4217 currency code of the disputed amount.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Dispute reason reported by the provider (e.g., "fraudulent", "product_not_received").
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Dispute outcome when resolved (e.g., "won", "lost", "warning_closed").
    /// </summary>
    public string? Outcome { get; init; }

    /// <summary>
    /// When the dispute got to this state, if the gateway says so. An older state never replaces a newer one, whatever the
    /// order in which the webhooks arrive.
    /// </summary>
    public DateTime? OccurredAtUtc { get; init; }

    /// <summary>
    /// Unique webhook event ID.
    /// </summary>
    public string? WebhookEventId { get; init; }
}
