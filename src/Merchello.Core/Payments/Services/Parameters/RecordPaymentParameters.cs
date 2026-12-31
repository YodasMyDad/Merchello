using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for recording a successful payment
/// </summary>
public class RecordPaymentParameters
{
    /// <summary>
    /// The invoice ID
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// The payment provider alias
    /// </summary>
    public required string ProviderAlias { get; init; }

    /// <summary>
    /// Transaction ID from the provider
    /// </summary>
    public required string TransactionId { get; init; }

    /// <summary>
    /// Optional original authorization transaction ID when a capture webhook reports a distinct capture
    /// transaction ID (e.g., PayPal PAYMENT.CAPTURE.COMPLETED or Buckaroo Capture push), allowing the
    /// existing Authorized payment to transition to Captured and adopt the new capture transaction ID
    /// instead of creating a duplicate payment record.
    /// </summary>
    public string? OriginalTransactionId { get; init; }

    /// <summary>
    /// Optional reference the gateway's webhooks use for this payment, when that is not <see cref="TransactionId"/>.
    /// Two charges with different references are always recorded as two payments.
    /// </summary>
    public string? GatewayReference { get; init; }

    /// <summary>
    /// Optional additional per-payment gateway references to match and persist alongside <see cref="GatewayReference"/>.
    /// </summary>
    public IReadOnlyList<string>? AdditionalGatewayReferences { get; init; }

    /// <summary>
    /// Optional idempotency key to deduplicate payment records.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Optional webhook event ID for deduplicating provider webhooks.
    /// </summary>
    public string? WebhookEventId { get; init; }

    /// <summary>
    /// Payment amount
    /// </summary>
    public required decimal Amount { get; init; }

    /// <summary>
    /// Optional ISO 4217 currency code reported by the payment provider or webhook.
    /// When supplied, validated against the invoice's presentment currency (fail-closed on mismatch).
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Optional description
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Optional fraud check response
    /// </summary>
    public string? FraudResponse { get; init; }

    /// <summary>
    /// Optional fraud/risk score (0-100 scale)
    /// </summary>
    public decimal? RiskScore { get; init; }

    /// <summary>
    /// Optional source of the risk score
    /// </summary>
    public string? RiskScoreSource { get; init; }

    /// <summary>
    /// Optional settlement/payout currency reported by provider (ISO 4217).
    /// </summary>
    public string? SettlementCurrencyCode { get; init; }

    /// <summary>
    /// Optional settlement exchange rate reported by provider.
    /// </summary>
    public decimal? SettlementExchangeRate { get; init; }

    /// <summary>
    /// Optional settlement amount reported by provider (may be net of fees).
    /// </summary>
    public decimal? SettlementAmount { get; init; }

    /// <summary>
    /// Optional settlement exchange rate source identifier.
    /// </summary>
    public string? SettlementExchangeRateSource { get; init; }

    /// <summary>
    /// The payment method alias within the provider (e.g., "purchaseorder", "cards").
    /// </summary>
    public string? MethodAlias { get; init; }

    /// <summary>
    /// The display name of the payment method (e.g., "Purchase Order", "Credit Card").
    /// Used for display on confirmation page and receipts.
    /// </summary>
    public string? MethodDisplayName { get; init; }

    /// <summary>
    /// Capture lifecycle status for the payment (defaults to Captured).
    /// Set to Authorized when recording an auth-only hold awaiting manual capture.
    /// </summary>
    public PaymentCaptureStatus CaptureStatus { get; init; } = PaymentCaptureStatus.Captured;

    /// <summary>
    /// See <see cref="WebhookProcessingResult.IsCapturedTotal"/>.
    /// </summary>
    public bool IsCapturedTotal { get; init; }

    /// <summary>
    /// See <see cref="WebhookProcessingResult.IsCapturedAmountUnknown"/>.
    /// </summary>
    public bool IsCapturedAmountUnknown { get; init; }

    /// <summary>
    /// Optional non-persisted provider <see cref="PaymentResult"/> carried onto the created <see cref="Payment"/>
    /// before notifications fire (e.g., so subscription provisioning can read first-time vaulted payment tokens).
    /// </summary>
    public PaymentResult? PaymentResult { get; init; }

    /// <summary>
    /// Refunds of this payment that already exist at the gateway. They are recorded right after it.
    /// </summary>
    public IReadOnlyList<WebhookRefundEntry>? Refunds { get; init; }

    /// <summary>
    /// Money a gateway took is always recorded, even when the invoice was cancelled in the meantime, so most callers
    /// can leave this false. Set it to true to also record a manual payment on a cancelled invoice. A gift card
    /// payment, a zero amount and a deleted invoice are refused either way.
    /// <para>
    /// If checkout or the unpaid invoice job cancelled the invoice, it is opened again with its orders on hold. If a
    /// person cancelled it, or another invoice for the same basket is already paid, it stays cancelled. Staff get an
    /// invoice note in every case.
    /// </para>
    /// </summary>
    public bool AllowRecordOnExpiredInvoice { get; init; }

    /// <summary>
    /// When true, persists the payment durably without immediately publishing <c>PaymentCreatedNotification</c>.
    /// Callers (such as post-purchase upsell processing) must subsequently invoke
    /// <see cref="Interfaces.IPaymentService.PublishPaymentCreatedNotificationAsync"/> once dependent
    /// invoice edits have completed so downstream consumers see accurate post-edit invoice totals.
    /// </summary>
    public bool DeferCreatedNotification { get; init; }
}
