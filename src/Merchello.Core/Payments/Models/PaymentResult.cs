using System.Collections.Generic;

namespace Merchello.Core.Payments.Models;

/// <summary>
/// Result of processing a payment.
/// </summary>
public class PaymentResult
{
    /// <summary>
    /// Whether the payment was processed successfully.
    /// </summary>
    public required bool Success { get; init; }

    /// <summary>
    /// Error message if Success is false.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Error code from the payment provider.
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Invoice ID associated with this payment result when hydrated from persisted idempotency records.
    /// </summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// Provider's transaction/payment ID.
    /// </summary>
    public string? TransactionId { get; init; }

    /// <summary>
    /// The reference we sent to the gateway with this payment, when its webhooks or its dashboard use that instead of
    /// <see cref="TransactionId"/>. Set it on an unconfirmed result too, so staff can look the payment up.
    /// </summary>
    public string? GatewayReference { get; init; }

    /// <summary>
    /// Optional additional per-payment gateway references (e.g., Shop Pay per-session <c>sourceIdentifier</c> alongside
    /// the Shopify order ID) so synchronous responses and webhooks still reconcile when one side lacks the primary ID.
    /// </summary>
    public IReadOnlyList<string>? AdditionalGatewayReferences { get; init; }

    /// <summary>
    /// Current status of the payment.
    /// </summary>
    public PaymentResultStatus Status { get; init; }

    /// <summary>
    /// Amount that was charged.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// Optional settlement/payout currency reported by provider (may differ from invoice currency).
    /// </summary>
    public string? SettlementCurrency { get; init; }

    /// <summary>
    /// Optional settlement exchange rate reported by provider.
    /// </summary>
    public decimal? SettlementExchangeRate { get; init; }

    /// <summary>
    /// Optional settlement amount reported by provider (may be net of fees).
    /// </summary>
    public decimal? SettlementAmount { get; init; }

    /// <summary>
    /// Additional data from the provider.
    /// </summary>
    public Dictionary<string, object>? ProviderData { get; init; }

    /// <summary>
    /// Action required to complete the payment (e.g., 3DS challenge, redirect).
    /// Only set when Status is RequiresAction.
    /// </summary>
    public PaymentActionRequired? ActionRequired { get; init; }

    /// <summary>
    /// Fraud/risk score returned by the provider (0-100 scale).
    /// </summary>
    public decimal? RiskScore { get; init; }

    /// <summary>
    /// Source of the risk score (e.g., "stripe-radar").
    /// </summary>
    public string? RiskScoreSource { get; init; }

    /// <summary>
    /// When true, no payment record is created but checkout completes successfully.
    /// Used for payment methods like Purchase Order where payment is received later.
    /// </summary>
    public bool SkipPaymentRecording { get; init; }

    /// <summary>
    /// Whether the provider could not be reached or could not report an outcome (timeout, 5xx, throttling).
    /// The payment may still have succeeded, so callers must not treat this as a decline or release
    /// split-tender gift card holds.
    /// </summary>
    public bool IsTransientFailure { get; init; }

    /// <summary>
    /// Set it on a failed result when the gateway said what became of this very payment: it was declined, cancelled or
    /// completely refunded. Leave it out when only the request failed, for example with an error about the API key or too many
    /// requests. When an earlier request with the same idempotency key got no clear answer, checkout keeps the payment
    /// unconfirmed until a result has this.
    /// </summary>
    public bool IsDefinitive { get; init; }

    /// <summary>
    /// Whether the gateway was not asked, mostly because another payment of the order is unfinished. Nothing was charged by this
    /// request, and it says nothing about the other payment. Show <see cref="ErrorMessage"/> and keep the gift cards.
    /// </summary>
    public bool WasNotSent { get; init; }

    /// <summary>
    /// Refunds of this payment that already existed when the gateway was asked. They are recorded together with it.
    /// </summary>
    public IReadOnlyList<WebhookRefundEntry>? Refunds { get; init; }

    /// <summary>
    /// Set it on an unconfirmed saved card charge when the gateway refuses the idempotency key because an earlier request
    /// used it with other details, and that payment could not be found. Checkout then takes no other payment for the order
    /// until the earlier one is settled, not even with a new key.
    /// </summary>
    public bool NeedsSettlement { get; init; }

    // =====================================================
    // Vaulted Payments
    // =====================================================

    /// <summary>
    /// Details of the vaulted payment method if SavePaymentMethod was true and successful.
    /// The checkout controller uses this to create the SavedPaymentMethod record.
    /// </summary>
    public VaultConfirmResult? VaultedMethodDetails { get; init; }

    // =====================================================
    // Factory methods
    // =====================================================

    /// <summary>
    /// Creates a failed payment result.
    /// </summary>
    public static PaymentResult Failed(string errorMessage, string? errorCode = null) => new()
    {
        Success = false,
        ErrorMessage = errorMessage,
        ErrorCode = errorCode,
        Status = PaymentResultStatus.Failed
    };

    /// <summary>
    /// Creates a result for a payment that the gateway itself reports as failed. See <see cref="IsDefinitive"/>.
    /// </summary>
    public static PaymentResult Declined(string errorMessage, string? errorCode = null) => new()
    {
        Success = false,
        ErrorMessage = errorMessage,
        ErrorCode = errorCode,
        Status = PaymentResultStatus.Failed,
        IsDefinitive = true
    };

    /// <summary>
    /// Creates a result for a payment whose outcome could not be confirmed. See <see cref="IsTransientFailure"/>.
    /// </summary>
    public static PaymentResult TransientFailure(string errorMessage, string? errorCode = null) => new()
    {
        Success = false,
        ErrorMessage = errorMessage,
        ErrorCode = errorCode,
        Status = PaymentResultStatus.Failed,
        IsTransientFailure = true
    };

    /// <summary>
    /// Creates a successful completed payment result.
    /// </summary>
    public static PaymentResult Completed(string transactionId, decimal amount) => new()
    {
        Success = true,
        TransactionId = transactionId,
        Amount = amount,
        Status = PaymentResultStatus.Completed
    };

    /// <summary>
    /// Creates a pending payment result (awaiting async confirmation).
    /// </summary>
    public static PaymentResult Pending(string transactionId, decimal amount) => new()
    {
        Success = true,
        TransactionId = transactionId,
        Amount = amount,
        Status = PaymentResultStatus.Pending
    };

    /// <summary>
    /// Creates an authorized (but not captured) payment result.
    /// </summary>
    public static PaymentResult Authorized(string transactionId, decimal amount) => new()
    {
        Success = true,
        TransactionId = transactionId,
        Amount = amount,
        Status = PaymentResultStatus.Authorized
    };

    /// <summary>
    /// Creates a cancelled payment result.
    /// </summary>
    public static PaymentResult Cancelled(string? message = null) => new()
    {
        Success = false,
        ErrorMessage = message ?? "Payment was cancelled",
        Status = PaymentResultStatus.Cancelled,
        IsDefinitive = true
    };
}
