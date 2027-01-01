using Merchello.Core.Accounting.Models;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Payments.Models;

/// <summary>
/// Result of processing a webhook from a payment provider.
/// </summary>
public class WebhookProcessingResult
{
    private Guid? _invoiceId;
    private IReadOnlyList<string>? _fallbackOriginalTransactionIds;

    /// <summary>
    /// Whether the webhook was processed successfully.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// The type of event that was processed.
    /// </summary>
    public WebhookEventType? EventType { get; init; }

    /// <summary>
    /// Unique webhook event identifier reported by the provider (e.g., Stripe event ID, PayPal webhook event ID).
    /// Used for event-level deduplication without blocking later lifecycle events for the same transaction.
    /// </summary>
    public string? EventId { get; init; }

    /// <summary>
    /// Transaction ID associated with this webhook event.
    /// </summary>
    public string? TransactionId { get; init; }

    /// <summary>
    /// The reference that is the same in every webhook about one payment, when <see cref="TransactionId"/> is not the ID
    /// the payment was stored with. A webhook with another reference is about another payment.
    /// </summary>
    public string? GatewayReference { get; init; }

    /// <summary>
    /// Optional additional per-payment gateway references (e.g., Shop Pay per-session <c>source_identifier</c> alongside
    /// the Shopify order ID) so synchronous responses and webhooks still reconcile without an Admin API token.
    /// </summary>
    public IReadOnlyList<string>? AdditionalGatewayReferences { get; init; }

    /// <summary>
    /// The idempotency key the payment was made with, when the provider stored it with the payment and the event has it.
    /// It names a payment exactly, also when its answer was lost and nothing else about it is known.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// When the event happened at the gateway, if it says so. Events can arrive late and in another order.
    /// </summary>
    public DateTime? OccurredAtUtc { get; set; }

    /// <summary>
    /// Invoice ID if this webhook is related to an invoice.
    /// </summary>
    public Guid? InvoiceId
    {
        get => _invoiceId;
        init => _invoiceId = value;
    }

    /// <summary>
    /// Amount involved in the event (e.g., payment amount, refund amount).
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// ISO 4217 currency code of the transaction amount reported by the provider (e.g., "USD", "GBP", "JPY").
    /// Used to validate against the invoice's presentment currency before recording payment.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Optional settlement/payout currency reported by provider.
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
    /// Fraud/risk score (0-100 scale). Higher = higher risk.
    /// </summary>
    public decimal? RiskScore { get; init; }

    /// <summary>
    /// Source of the risk score (e.g., "stripe-radar").
    /// </summary>
    public string? RiskScoreSource { get; init; }

    /// <summary>
    /// Error message if Success is false.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Original payment transaction ID for secondary events (e.g., charge.refunded -> PaymentIntent ID,
    /// dispute -> Charge/PaymentIntent ID, PayPal capture refund -> Capture ID).
    /// </summary>
    public string? OriginalTransactionId { get; init; }

    /// <summary>
    /// Optional ordered fallback original payment transaction identifiers when a payment may have been stored
    /// under an alternate provider ID (e.g., Stripe Charge ID <c>ch_*</c> or legacy subscription renewal invoice ID <c>in_*</c>).
    /// </summary>
    public IReadOnlyList<string>? FallbackOriginalTransactionIds
    {
        get => _fallbackOriginalTransactionIds;
        init => _fallbackOriginalTransactionIds = value;
    }

    /// <summary>
    /// Why the gateway could not say which order a refund or dispute is about. If the payment is not found without that
    /// answer, the webhook is answered with an error, so that the gateway sends it again.
    /// </summary>
    public string? OrderLookupError { get; init; }

    /// <summary>
    /// Optional list of individual canonical refunds when a single charge-level refund webhook
    /// (such as Stripe <c>charge.refunded</c>) covers multiple partial refunds, or the failed refunds when a RefundFailed
    /// webhook covers more than one.
    /// </summary>
    public IReadOnlyList<WebhookRefundEntry>? RefundEntries { get; init; }

    /// <summary>
    /// The disputes when a dispute webhook is about more than one. They are used in place of the dispute in the other
    /// properties. A RefundCompleted or RefundFailed webhook can have them as well, next to its refund.
    /// </summary>
    public IReadOnlyList<WebhookDisputeEntry>? DisputeEntries { get; init; }

    /// <summary>
    /// Optional human-readable reason reported by the provider (e.g., refund reason, dispute reason, failure message).
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Optional dispute resolution outcome (e.g., "won", "lost", "warning_closed").
    /// </summary>
    public string? DisputeOutcome { get; init; }

    /// <summary>
    /// True when the gateway does not say which dispute of the payment a dispute webhook is about, so that
    /// <see cref="TransactionId"/> is another reference, which can differ between two webhooks about one dispute. Leave it
    /// false when every webhook about a dispute has the same ID: a payment can then have more than one open dispute.
    /// </summary>
    public bool IsUnnamedDispute { get; init; }

    /// <summary>
    /// True when a PaymentCompleted webhook represents an authorization hold awaiting manual capture
    /// rather than settled/captured funds.
    /// </summary>
    public bool IsAuthorizedOnly { get; init; }

    /// <summary>
    /// True when a RefundCompleted webhook reports the cumulative total refunded on the payment
    /// rather than an individual refund delta (e.g., Mollie payment.amountRefunded).
    /// </summary>
    public bool IsCumulativeRefundAmount { get; init; }

    /// <summary>
    /// True when <see cref="Amount"/> of a captured payment is everything the gateway has captured on it so far, read from
    /// the gateway itself. A later capture of the same payment then raises the recorded amount, which it never lowers, and
    /// a payment that was recorded as voided counts again. Leave it false for the amount of a single capture.
    /// </summary>
    public bool IsCapturedTotal { get; init; }

    /// <summary>
    /// True when the gateway said that the payment was captured, but not for how much, so that <see cref="Amount"/> is the
    /// amount of the whole order. The amount that Merchello asked for then counts, when that was less.
    /// </summary>
    public bool IsCapturedAmountUnknown { get; init; }

    /// <summary>
    /// True when a RefundCompleted webhook has no <see cref="Amount"/> because everything that is left of the payment went
    /// back to the customer.
    /// </summary>
    public bool IsFullRefund { get; init; }

    /// <summary>
    /// Whether this webhook event was already processed (idempotency check).
    /// </summary>
    public bool AlreadyProcessed { get; init; }

    /// <summary>
    /// Normalized subscription lifecycle payload for Subscription* webhook events (P5.1).
    /// </summary>
    public SubscriptionWebhookData? SubscriptionData { get; init; }

    /// <summary>
    /// Vaulted payment method details extracted from setup-mode / vault webhooks (e.g. Stripe Checkout mode=setup or setup_intent.succeeded).
    /// </summary>
    public VaultConfirmResult? VaultedMethodDetails { get => _vaultedMethodDetails; init => _vaultedMethodDetails = value; }

    private VaultConfirmResult? _vaultedMethodDetails;

    /// <summary>
    /// Creates a successful result.
    /// </summary>
    public static WebhookProcessingResult Successful(
        WebhookEventType eventType,
        string transactionId,
        Guid? invoiceId = null,
        decimal? amount = null,
        string? settlementCurrency = null,
        decimal? settlementExchangeRate = null,
        decimal? settlementAmount = null,
        decimal? riskScore = null,
        string? riskScoreSource = null,
        string? eventId = null,
        string? currencyCode = null,
        string? originalTransactionId = null,
        string? reason = null,
        string? disputeOutcome = null,
        bool isAuthorizedOnly = false,
        bool isCumulativeRefundAmount = false) =>
        Successful(
            eventType,
            transactionId,
            subscriptionData: null,
            invoiceId: invoiceId,
            amount: amount,
            settlementCurrency: settlementCurrency,
            settlementExchangeRate: settlementExchangeRate,
            settlementAmount: settlementAmount,
            riskScore: riskScore,
            riskScoreSource: riskScoreSource,
            eventId: eventId,
            currencyCode: currencyCode,
            originalTransactionId: originalTransactionId,
            reason: reason,
            disputeOutcome: disputeOutcome,
            isAuthorizedOnly: isAuthorizedOnly,
            isCumulativeRefundAmount: isCumulativeRefundAmount);

    /// <summary>
    /// Creates a successful result including subscription webhook lifecycle data.
    /// </summary>
    public static WebhookProcessingResult Successful(
        WebhookEventType eventType,
        string transactionId,
        SubscriptionWebhookData? subscriptionData,
        Guid? invoiceId = null,
        decimal? amount = null,
        string? settlementCurrency = null,
        decimal? settlementExchangeRate = null,
        decimal? settlementAmount = null,
        decimal? riskScore = null,
        string? riskScoreSource = null,
        string? eventId = null,
        string? currencyCode = null,
        string? originalTransactionId = null,
        string? reason = null,
        string? disputeOutcome = null,
        bool isAuthorizedOnly = false,
        bool isCumulativeRefundAmount = false) => new()
    {
        Success = true,
        EventType = eventType,
        EventId = eventId,
        TransactionId = transactionId,
        OriginalTransactionId = originalTransactionId,
        InvoiceId = invoiceId,
        Amount = amount,
        CurrencyCode = string.IsNullOrWhiteSpace(currencyCode) ? null : currencyCode.Trim().ToUpperInvariant(),
        SettlementCurrency = string.IsNullOrWhiteSpace(settlementCurrency) ? null : settlementCurrency.Trim().ToUpperInvariant(),
        SettlementExchangeRate = settlementExchangeRate,
        SettlementAmount = settlementAmount,
        RiskScore = riskScore,
        RiskScoreSource = riskScoreSource,
        Reason = reason,
        DisputeOutcome = disputeOutcome,
        IsAuthorizedOnly = isAuthorizedOnly,
        IsCumulativeRefundAmount = isCumulativeRefundAmount,
        SubscriptionData = subscriptionData
    };

    /// <summary>
    /// The same event, about another invoice than the one the gateway named.
    /// </summary>
    internal WebhookProcessingResult ForInvoice(Guid invoiceId)
    {
        var copy = (WebhookProcessingResult)MemberwiseClone();
        copy._invoiceId = invoiceId;
        return copy;
    }

    /// <summary>
    /// The same event, about a payment that was found by its gateway reference.
    /// </summary>
    internal WebhookProcessingResult ForPayment(Payment payment)
    {
        var copy = (WebhookProcessingResult)MemberwiseClone();
        copy._invoiceId ??= payment.InvoiceId;
        if (!string.IsNullOrWhiteSpace(payment.TransactionId))
        {
            copy._fallbackOriginalTransactionIds = [payment.TransactionId, .. _fallbackOriginalTransactionIds ?? []];
        }

        return copy;
    }

    /// <summary>
    /// The same event, with the payment method that the gateway kept.
    /// </summary>
    internal WebhookProcessingResult WithVaultedMethod(VaultConfirmResult? method)
    {
        var copy = (WebhookProcessingResult)MemberwiseClone();
        copy._vaultedMethodDetails = method;
        return copy;
    }

    /// <summary>
    /// Creates a result indicating the event was already processed.
    /// </summary>
    public static WebhookProcessingResult Duplicate(string transactionId) => new()
    {
        Success = true,
        AlreadyProcessed = true,
        TransactionId = transactionId
    };

    /// <summary>
    /// Creates a failure result.
    /// </summary>
    public static WebhookProcessingResult Failure(string errorMessage) => new()
    {
        Success = false,
        ErrorMessage = errorMessage
    };
}
