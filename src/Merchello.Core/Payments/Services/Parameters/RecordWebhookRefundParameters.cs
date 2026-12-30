namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for reconciling an inbound refund webhook from a payment provider.
/// </summary>
public class RecordWebhookRefundParameters
{
    /// <summary>
    /// Payment provider alias (e.g., "stripe", "paypal", "mollie").
    /// </summary>
    public required string ProviderAlias { get; init; }

    /// <summary>
    /// Refund transaction ID reported by the provider (or payment ID for providers without distinct refund IDs).
    /// </summary>
    public required string RefundTransactionId { get; init; }

    /// <summary>
    /// Original payment transaction ID that was refunded, when provided separately from RefundTransactionId.
    /// </summary>
    public string? OriginalTransactionId { get; init; }

    /// <summary>
    /// Optional ordered fallback original payment transaction IDs (e.g., Stripe <c>ch_*</c> or legacy renewal <c>in_*</c>).
    /// </summary>
    public IReadOnlyList<string>? FallbackOriginalTransactionIds { get; init; }

    /// <summary>
    /// Invoice ID if present in webhook metadata (fallback lookup when transaction IDs differ).
    /// </summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// Why the gateway could not say which order this is about. When no payment is found, this is returned as an error
    /// instead of a warning, so that the gateway sends the webhook again.
    /// </summary>
    public string? OrderLookupError { get; init; }

    /// <summary>
    /// Refund amount reported by the provider (positive value).
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// ISO 4217 currency code reported by the provider.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Unique webhook event ID for idempotent deduplication.
    /// </summary>
    public string? WebhookEventId { get; init; }

    /// <summary>
    /// Optional refund reason reported by the provider.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// True when the provider reports the cumulative total refunded amount across all refunds on the payment
    /// (e.g., Mollie payment.amountRefunded) rather than an individual refund delta.
    /// </summary>
    public bool IsCumulativeAmount { get; init; }

    /// <summary>
    /// True when the provider explicitly signals a full refund without reporting a numeric amount.
    /// When false (the default), webhooks omitting a positive amount are ignored instead of fabricating a 100% refund.
    /// </summary>
    public bool IsFullRefund { get; init; }
}
