using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Payment record DTO
/// </summary>
public class PaymentDto
{
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public decimal? AmountInStoreCurrency { get; set; }
    public string? SettlementCurrencyCode { get; set; }
    public decimal? SettlementExchangeRate { get; set; }
    public decimal? SettlementAmount { get; set; }
    public string? SettlementExchangeRateSource { get; set; }
    public string? PaymentMethod { get; set; }
    public string? PaymentProviderAlias { get; set; }
    public PaymentType PaymentType { get; set; }
    public string? TransactionId { get; set; }
    public string? Description { get; set; }
    public bool IsPaymentSuccessful { get; set; }
    public string? RefundReason { get; set; }
    public Guid? ParentPaymentId { get; set; }
    public DateTime DateCreated { get; set; }

    /// <summary>
    /// Fraud/risk score (0-100 scale). Higher = higher risk.
    /// </summary>
    public decimal? RiskScore { get; set; }

    /// <summary>
    /// Source of the risk score (e.g., "stripe-radar", "signifyd")
    /// </summary>
    public string? RiskScoreSource { get; set; }

    /// <summary>
    /// Risk level classification based on RiskScore.
    /// Values: "high" (>=75), "medium" (>=50), "low" (>=25), "minimal" (&lt;25), null (no risk score).
    /// Calculated by backend to ensure consistency - frontend should use this instead of local threshold logic.
    /// </summary>
    public string? RiskLevel { get; set; }

    /// <summary>
    /// Child refund payments (if any)
    /// </summary>
    public List<PaymentDto>? Refunds { get; set; }

    /// <summary>
    /// Calculated refundable amount (original amount minus existing refunds and lost chargebacks)
    /// </summary>
    public decimal RefundableAmount { get; set; }

    /// <summary>
    /// A refund of this payment got no clear answer from the payment gateway, and staff have to answer it in the refund
    /// window. It can be there when nothing is left to refund.
    /// </summary>
    public bool HasUnconfirmedRefund { get; set; }

    /// <summary>
    /// Total amount already refunded on this payment (excludes lost chargebacks).
    /// </summary>
    public decimal RefundedAmount { get; set; }

    /// <summary>
    /// Total amount reversed via lost chargebacks on this payment (excludes merchant refunds).
    /// </summary>
    public decimal ChargedBackAmount { get; set; }

    /// <summary>
    /// Whether the payment can be refunded via the original provider.
    /// False when: provider not found, provider disabled, or provider doesn't support refunds.
    /// </summary>
    public bool CanRefundViaProvider { get; set; }

    /// <summary>
    /// Human-readable reason why provider refund is not available.
    /// Only populated when CanRefundViaProvider is false and payment has a provider alias.
    /// </summary>
    public string? CannotRefundViaProviderReason { get; set; }

    /// <summary>
    /// Whether the provider supports partial refunds.
    /// Only relevant when CanRefundViaProvider is true.
    /// </summary>
    public bool SupportsPartialRefunds { get; set; }

    /// <summary>
    /// Capture lifecycle status (Captured, Authorized, Voided).
    /// </summary>
    public PaymentCaptureStatus CaptureStatus { get; set; } = PaymentCaptureStatus.Captured;

    /// <summary>
    /// Human-readable label for CaptureStatus (e.g., "Captured", "Authorized", "Voided").
    /// </summary>
    public string CaptureStatusLabel { get; set; } = "Captured";

    /// <summary>
    /// Original authorized amount before capture (populated for auth-and-capture payments).
    /// </summary>
    public decimal? AuthorizedAmount { get; set; }

    /// <summary>
    /// UTC timestamp when an authorized payment was captured.
    /// </summary>
    public DateTime? DateCapturedUtc { get; set; }

    /// <summary>
    /// Whether this authorized payment can be captured via its payment provider.
    /// </summary>
    public bool CanCaptureViaProvider { get; set; }

    /// <summary>
    /// Human-readable reason why provider capture is unavailable when CaptureStatus is Authorized.
    /// </summary>
    public string? CannotCaptureViaProviderReason { get; set; }

    /// <summary>
    /// Whether this authorized payment can be voided/released.
    /// </summary>
    public bool CanVoidAuthorization { get; set; }

    /// <summary>
    /// Whether this payment currently has an active dispute/chargeback.
    /// </summary>
    public bool IsDisputed { get; set; }

    /// <summary>
    /// Dispute status reported by the provider (e.g., "open", "won", "lost").
    /// </summary>
    public string? DisputeStatus { get; set; }

    /// <summary>
    /// Dispute reason reported by the provider.
    /// </summary>
    public string? DisputeReason { get; set; }

    /// <summary>
    /// UTC timestamp when the dispute was opened or last updated.
    /// </summary>
    public DateTime? DateDisputedUtc { get; set; }
}
