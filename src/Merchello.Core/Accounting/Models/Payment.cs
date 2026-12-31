using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Models;

public class Payment
{
    /// <summary>
    /// Payment Id
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// The invoice id
    /// </summary>
    public Guid InvoiceId { get; set; }

    /// <summary>
    /// Invoice this payment is for
    /// </summary>
    public Invoice Invoice { get; set; } = default!;

    /// <summary>
    /// Amount of this payment (negative for refunds)
    /// </summary>
    public decimal Amount { get; set; }

    /// <summary>
    /// Payment currency (should match the invoice currency) - ISO 4217.
    /// </summary>
    public string CurrencyCode { get; set; } = "USD";

    /// <summary>
    /// Store currency equivalent of this payment amount ("shop money").
    /// </summary>
    public decimal? AmountInStoreCurrency { get; set; }

    /// <summary>
    /// Optional settlement currency reported by the payment provider - ISO 4217.
    /// </summary>
    public string? SettlementCurrencyCode { get; set; }

    /// <summary>
    /// Optional settlement exchange rate reported by the payment provider.
    /// </summary>
    public decimal? SettlementExchangeRate { get; set; }

    /// <summary>
    /// Optional settlement amount reported by the payment provider (may be net of fees).
    /// </summary>
    public decimal? SettlementAmount { get; set; }

    /// <summary>
    /// Optional settlement exchange rate source (e.g. "stripe", "paypal", "manual").
    /// </summary>
    public string? SettlementExchangeRateSource { get; set; }

    /// <summary>
    /// Payment method (legacy field, use PaymentProviderAlias for new payments)
    /// </summary>
    public string? PaymentMethod { get; set; }

    /// <summary>
    /// The payment provider alias used (e.g., "stripe", "paypal")
    /// </summary>
    public string? PaymentProviderAlias { get; set; }

    /// <summary>
    /// Type of payment record
    /// </summary>
    public PaymentType PaymentType { get; set; } = PaymentType.Payment;

    /// <summary>
    /// Transaction Id from the payment provider
    /// </summary>
    public string? TransactionId { get; set; }

    /// <summary>
    /// Details and response from any built in fraud tools
    /// </summary>
    public string? FraudResponse { get; set; }

    /// <summary>
    /// Numeric fraud/risk score (0-100 scale). Higher = higher risk.
    /// </summary>
    public decimal? RiskScore { get; set; }

    /// <summary>
    /// Source of the risk score (e.g., "stripe-radar", "signifyd").
    /// </summary>
    public string? RiskScoreSource { get; set; }

    /// <summary>
    /// Description about the payment
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether this payment was a success
    /// </summary>
    public bool PaymentSuccess { get; set; }

    /// <summary>
    /// Capture lifecycle status for auth-and-capture flows.
    /// Defaults to Captured for standard immediate-capture payments.
    /// </summary>
    public PaymentCaptureStatus CaptureStatus { get; set; } = PaymentCaptureStatus.Captured;

    /// <summary>
    /// Original authorized amount before capture (preserved for partial capture auditing).
    /// On a refund: the part of it that the customer does not owe again.
    /// </summary>
    public decimal? AuthorizedAmount { get; set; }

    /// <summary>
    /// For a refund: the part of it that the customer does not owe again. Null for a refund of an older version. Kept in
    /// <see cref="AuthorizedAmount"/>, which a refund does not need for anything else.
    /// </summary>
    internal decimal? RefundNotOwed
    {
        get => AuthorizedAmount;
        set => AuthorizedAmount = value;
    }

    /// <summary>
    /// UTC timestamp when an authorized payment was captured.
    /// </summary>
    public DateTime? DateCapturedUtc { get; set; }

    /// <summary>
    /// Whether this payment currently has an active dispute/chargeback.
    /// </summary>
    public bool IsDisputed { get; set; }

    /// <summary>
    /// Current or final dispute status reported by the payment provider (e.g., "open", "won", "lost").
    /// </summary>
    public string? DisputeStatus { get; set; }

    /// <summary>
    /// Reason reported by the payment provider for a dispute/chargeback.
    /// </summary>
    public string? DisputeReason { get; set; }

    /// <summary>
    /// UTC timestamp when the dispute was opened or last updated.
    /// </summary>
    public DateTime? DateDisputedUtc { get; set; }

    /// <summary>
    /// Reason for refund (if PaymentType is Refund/PartialRefund)
    /// </summary>
    public string? RefundReason { get; set; }

    /// <summary>
    /// Parent payment ID (for refunds linking to original payment)
    /// </summary>
    public Guid? ParentPaymentId { get; set; }

    /// <summary>
    /// Navigation to parent payment (for refunds)
    /// </summary>
    public Payment? ParentPayment { get; set; }

    /// <summary>
    /// Child refund payments
    /// </summary>
    public virtual ICollection<Payment>? Refunds { get; set; }

    /// <summary>
    /// Date created
    /// </summary>
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Idempotency key for preventing duplicate payments.
    /// Provided by the client during payment creation.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// Webhook event ID for deduplication.
    /// Set when the payment is created/updated via a provider webhook.
    /// </summary>
    public string? WebhookEventId { get; set; }

    // =====================================================
    // Non-persisted properties (populated at runtime)
    // =====================================================

    /// <summary>
    /// The original PaymentResult from the provider.
    /// Not persisted to database - only available immediately after ProcessPaymentAsync.
    /// Contains VaultedMethodDetails if payment method was saved during checkout.
    /// </summary>
    public PaymentResult? PaymentResult { get; set; }
}
