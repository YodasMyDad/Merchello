namespace Merchello.Core.Payments.Models;

/// <summary>
/// Result of processing an express checkout payment.
/// </summary>
public class ExpressCheckoutResult
{
    /// <summary>
    /// Whether the payment was processed successfully.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Error message if the payment failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Error code from the provider (if any).
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>
    /// Whether the outcome could not be confirmed, so the shopper may still have been charged.
    /// See <see cref="PaymentResult.IsTransientFailure"/>.
    /// </summary>
    public bool IsTransientFailure { get; set; }

    /// <summary>
    /// Whether the gateway said that this very payment failed. See <see cref="PaymentResult.IsDefinitive"/>.
    /// </summary>
    public bool IsDefinitive { get; set; }

    /// <summary>
    /// The payment status after processing.
    /// </summary>
    public PaymentResultStatus Status { get; set; }

    /// <summary>
    /// The transaction ID from the payment provider.
    /// </summary>
    public string? TransactionId { get; set; }

    /// <summary>
    /// Optional reference the gateway uses for this payment, when that is not <see cref="TransactionId"/>. Set it also when
    /// the outcome could not be confirmed, so that staff can look the payment up.
    /// </summary>
    public string? GatewayReference { get; set; }

    /// <summary>
    /// The amount that was charged.
    /// </summary>
    public decimal Amount { get; set; }

    /// <summary>
    /// Optional provider-specific data to store with the payment.
    /// </summary>
    public Dictionary<string, string>? ProviderData { get; set; }

    /// <summary>
    /// Optional settlement/payout currency reported by the provider (ISO 4217).
    /// </summary>
    public string? SettlementCurrency { get; set; }

    /// <summary>
    /// Optional settlement exchange rate reported by the provider.
    /// </summary>
    public decimal? SettlementExchangeRate { get; set; }

    /// <summary>
    /// Optional settlement amount reported by the provider (may be net of fees).
    /// </summary>
    public decimal? SettlementAmount { get; set; }

    /// <summary>
    /// Optional fraud/risk score (0-100 scale).
    /// </summary>
    public decimal? RiskScore { get; set; }

    /// <summary>
    /// Optional source of the risk score (e.g., "stripe-radar").
    /// </summary>
    public string? RiskScoreSource { get; set; }

    /// <summary>
    /// Creates a successful express checkout result.
    /// </summary>
    public static ExpressCheckoutResult Completed(string transactionId, decimal amount) => new()
    {
        Success = true,
        Status = PaymentResultStatus.Completed,
        TransactionId = transactionId,
        Amount = amount
    };

    /// <summary>
    /// Creates a pending express checkout result (awaiting webhook confirmation).
    /// </summary>
    public static ExpressCheckoutResult Pending(string transactionId, decimal amount) => new()
    {
        Success = true,
        Status = PaymentResultStatus.Pending,
        TransactionId = transactionId,
        Amount = amount
    };

    /// <summary>
    /// Creates a failed express checkout result.
    /// </summary>
    public static ExpressCheckoutResult Failed(string error, string? errorCode = null) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = error,
        ErrorCode = errorCode
    };

    /// <summary>
    /// Creates a result for an express payment whose outcome could not be confirmed.
    /// </summary>
    public static ExpressCheckoutResult TransientFailure(string error, string? errorCode = null) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = error,
        ErrorCode = errorCode,
        IsTransientFailure = true
    };
}
