namespace Merchello.Core.Payments.Models;

/// <summary>
/// Complete payment status details for an invoice.
/// This is the single source of truth for payment status calculations.
/// </summary>
public record PaymentStatusDetails
{
    /// <summary>
    /// The overall payment status.
    /// </summary>
    public InvoicePaymentStatus Status { get; init; }

    /// <summary>
    /// Human-readable status display text.
    /// </summary>
    public string StatusDisplay { get; init; } = string.Empty;

    /// <summary>
    /// Total amount paid (sum of successful captured Payment type transactions).
    /// </summary>
    public decimal TotalPaid { get; init; }

    /// <summary>
    /// Total amount currently authorized (held) awaiting manual capture.
    /// </summary>
    public decimal TotalAuthorized { get; init; }

    /// <summary>
    /// Total amount authorized in store currency (for multi-currency orders).
    /// </summary>
    public decimal? TotalAuthorizedInStoreCurrency { get; init; }

    /// <summary>
    /// Whether any payment on the invoice currently has an open dispute/chargeback.
    /// </summary>
    public bool HasActiveDispute { get; init; }

    /// <summary>
    /// Total amount refunded (sum of Refund/PartialRefund transactions).
    /// </summary>
    public decimal TotalRefunded { get; init; }

    /// <summary>
    /// Total amount reversed due to lost chargebacks (sum of Chargeback transactions).
    /// </summary>
    public decimal TotalChargedBack { get; init; }

    /// <summary>
    /// Net payment amount (TotalPaid - TotalRefunded - TotalChargedBack).
    /// </summary>
    public decimal NetPayment { get; init; }

    /// <summary>
    /// What the customer still has to pay. Money that was refunded on a paid order is not in it.
    /// </summary>
    public decimal BalanceDue { get; init; }

    /// <summary>
    /// What is missing from the invoice total because it was refunded, and is not asked for again.
    /// </summary>
    public decimal RefundedNotOwed { get; init; }

    /// <summary>
    /// Total amount paid in store currency (for multi-currency orders).
    /// </summary>
    public decimal? TotalPaidInStoreCurrency { get; init; }

    /// <summary>
    /// Total amount refunded in store currency.
    /// </summary>
    public decimal? TotalRefundedInStoreCurrency { get; init; }

    /// <summary>
    /// Total amount reversed due to lost chargebacks in store currency.
    /// </summary>
    public decimal? TotalChargedBackInStoreCurrency { get; init; }

    /// <summary>
    /// Net payment amount in store currency.
    /// </summary>
    public decimal? NetPaymentInStoreCurrency { get; init; }

    /// <summary>
    /// Remaining balance due in store currency.
    /// </summary>
    public decimal? BalanceDueInStoreCurrency { get; init; }

    /// <summary>
    /// Amount overpaid beyond the invoice total (netPayment - invoiceTotal when positive).
    /// Always >= 0. Represents funds that should be refunded to the customer.
    /// </summary>
    public decimal CreditDue { get; init; }

    /// <summary>
    /// Amount overpaid in store currency (for multi-currency orders).
    /// </summary>
    public decimal? CreditDueInStoreCurrency { get; init; }

    /// <summary>
    /// Maximum fraud/risk score across all payments (0-100 scale).
    /// Null if no payments have risk scores.
    /// </summary>
    public decimal? MaxRiskScore { get; init; }

    /// <summary>
    /// Source of the maximum risk score.
    /// </summary>
    public string? MaxRiskScoreSource { get; init; }

    /// <summary>
    /// Risk level classification based on MaxRiskScore.
    /// Values: "high" (>=75), "medium" (>=50), "low" (>=25), "minimal" (&lt;25), null (no risk score).
    /// Calculated by backend to ensure consistency - frontend should use this instead of local threshold logic.
    /// </summary>
    public string? RiskLevel { get; init; }

    /// <summary>
    /// Gets the risk level classification for a risk score.
    /// </summary>
    public static string? GetRiskLevel(decimal? riskScore)
    {
        if (riskScore == null) return null;
        return riskScore.Value switch
        {
            >= 75 => "high",
            >= 50 => "medium",
            >= 25 => "low",
            _ => "minimal"
        };
    }

    /// <summary>
    /// Gets the display text for a payment status.
    /// </summary>
    public static string GetStatusDisplay(InvoicePaymentStatus status) => status switch
    {
        InvoicePaymentStatus.Paid => "Paid",
        InvoicePaymentStatus.PartiallyPaid => "Partially Paid",
        InvoicePaymentStatus.PartiallyRefunded => "Partially Refunded",
        InvoicePaymentStatus.Refunded => "Refunded",
        InvoicePaymentStatus.ChargedBack => Constants.StatusLabels.Payment.ChargedBack,
        InvoicePaymentStatus.Authorized => "Authorized",
        InvoicePaymentStatus.AwaitingPayment => "Awaiting Payment",
        _ => "Unpaid"
    };
}
