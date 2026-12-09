namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Response from capturing a widget order.
/// Used by providers implementing the create-order/capture pattern.
/// </summary>
public class CaptureWidgetOrderResultDto
{
    /// <summary>
    /// Whether the payment was captured successfully.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// The invoice ID created for this order.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// The payment ID if payment was recorded.
    /// </summary>
    public Guid? PaymentId { get; set; }

    /// <summary>
    /// The transaction ID from the provider.
    /// </summary>
    public string? TransactionId { get; set; }

    /// <summary>
    /// URL to redirect the customer to (confirmation page).
    /// </summary>
    public string? RedirectUrl { get; set; }

    /// <summary>
    /// Whether post-purchase upsell offers are active for this invoice.
    /// Enables headless/SPA clients to route to post-purchase without parsing RedirectUrl.
    /// </summary>
    public bool HasPostPurchaseOffers { get; set; }

    /// <summary>
    /// Whether a payment method was saved after capture.
    /// </summary>
    public bool PaymentMethodSaved { get; set; }

    /// <summary>
    /// Error message if capture failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Correlation ID for error tracking and support troubleshooting.
    /// Populated when Success is false.
    /// </summary>
    public string? CorrelationId { get; set; }

    /// <summary>
    /// True when the widget payment was accepted asynchronously and is awaiting final webhook settlement
    /// (e.g., Shop Pay PROCESSING receipt awaiting orders/paid).
    /// </summary>
    public bool IsPending { get; set; }

    /// <summary>
    /// True when additional customer action (such as 3DS or wallet redirect) is required to finalize payment.
    /// </summary>
    public bool RequiresAction { get; set; }

    /// <summary>
    /// Optional redirect/challenge URL when <see cref="RequiresAction"/> is true.
    /// </summary>
    public string? ActionUrl { get; set; }

    /// <summary>
    /// Normalized status string (e.g. "completed", "authorized", "pending", "requires_action", "failed").
    /// </summary>
    public string? Status { get; set; }
}
