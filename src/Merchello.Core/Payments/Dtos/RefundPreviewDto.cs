namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Result of a refund preview calculation.
/// </summary>
public class RefundPreviewDto
{
    /// <summary>
    /// The payment ID being previewed.
    /// </summary>
    public Guid PaymentId { get; set; }

    /// <summary>
    /// The total refundable amount for this payment.
    /// </summary>
    public decimal RefundableAmount { get; set; }

    /// <summary>
    /// The calculated refund amount based on request (amount or percentage).
    /// </summary>
    public decimal RequestedAmount { get; set; }

    /// <summary>
    /// The currency code for the refund amounts.
    /// </summary>
    public required string CurrencyCode { get; set; }

    /// <summary>
    /// Whether the payment provider supports partial refunds.
    /// </summary>
    public bool SupportsPartialRefund { get; set; }

    /// <summary>
    /// Whether the payment provider supports refunds at all.
    /// </summary>
    public bool SupportsRefund { get; set; }

    /// <summary>
    /// The payment provider alias handling this payment.
    /// </summary>
    public string? ProviderAlias { get; set; }

    /// <summary>
    /// Formatted refundable amount for display.
    /// </summary>
    public string? FormattedRefundableAmount { get; set; }

    /// <summary>
    /// Formatted requested amount for display.
    /// </summary>
    public string? FormattedRequestedAmount { get; set; }

    /// <summary>
    /// Requested refund amount converted into canonical store currency (for multi-currency cap evaluation).
    /// </summary>
    public decimal? RequestedAmountInStoreCurrency { get; set; }

    /// <summary>
    /// Canonical store currency code used for refund cap comparisons.
    /// </summary>
    public string? StoreCurrencyCode { get; set; }

    /// <summary>
    /// Currency symbol for <see cref="StoreCurrencyCode"/>.
    /// </summary>
    public string? StoreCurrencySymbol { get; set; }

    /// <summary>
    /// Current user's maximum authorized refund amount in store currency (<see langword="null"/> when unlimited).
    /// </summary>
    public decimal? UserMaxRefundAmount { get; set; }

    /// <summary>
    /// Whether the user's refund cap is evaluated cumulatively across all refunds on the invoice.
    /// </summary>
    public bool EnforceRefundCapPerInvoice { get; set; }

    /// <summary>
    /// Previously refunded total on the same invoice in store currency.
    /// </summary>
    public decimal? ExistingRefundedInStoreCurrency { get; set; }

    /// <summary>
    /// Whether the requested refund exceeds the current user's refund limit.
    /// </summary>
    public bool IsRefundLimitExceeded { get; set; }

    /// <summary>
    /// Human-readable explanation when <see cref="IsRefundLimitExceeded"/> is <see langword="true"/>.
    /// </summary>
    public string? RefundLimitExceededReason { get; set; }
}
