namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to capture an approved widget order.
/// Called after the user approves payment in the provider's UI (e.g., PayPal popup, Klarna modal).
/// </summary>
public class CaptureWidgetOrderDto
{
    /// <summary>
    /// The provider-specific order ID that was approved.
    /// </summary>
    public required string OrderId { get; set; }

    /// <summary>
    /// The payment session ID from the payment session creation.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// The invoice ID associated with this payment.
    /// Required for capturing the payment.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// Optional method alias to identify the payment method used.
    /// Used for display purposes on confirmation page (e.g., "PayPal", "Credit/Debit Card").
    /// </summary>
    public string? MethodAlias { get; set; }

    // =====================================================
    // Vaulted Payments
    // =====================================================

    /// <summary>
    /// Whether to save this payment method for future use.
    /// Only applies when provider supports vaulting and vaulting is enabled.
    /// </summary>
    public bool SavePaymentMethod { get; set; }

    /// <summary>
    /// Make this the default saved method if saving.
    /// </summary>
    public bool SetAsDefaultMethod { get; set; }

    /// <summary>
    /// Optional payment method token returned by the widget SDK.
    /// </summary>
    public string? PaymentMethodToken { get; set; }

    /// <summary>
    /// Optional provider-specific form/confirmation metadata from the widget SDK.
    /// </summary>
    public Dictionary<string, string>? FormData { get; set; }

    /// <summary>
    /// Whether the customer accepted store order terms (enforced server-side when required).
    /// </summary>
    public bool? AcceptedTerms { get; set; }

    /// <summary>
    /// Whether the customer authorized recurring billing (enforced server-side when order contains subscriptions).
    /// </summary>
    public bool? AcceptedRecurringBilling { get; set; }

    /// <summary>
    /// Optional client-supplied idempotency key to prevent duplicate charges on widget capture retries.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// Optional payment method metadata returned by the widget SDK (e.g. Shop Pay paymentMethodData).
    /// Supports nested JSON objects/arrays emitted by wallet SDKs.
    /// </summary>
    public Dictionary<string, object?>? PaymentMethodData { get; set; }
}
