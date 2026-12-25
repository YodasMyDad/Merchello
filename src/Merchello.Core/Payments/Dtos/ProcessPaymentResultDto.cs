namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Result of processing a payment
/// </summary>
public class ProcessPaymentResultDto
{
    /// <summary>
    /// Whether the payment was processed successfully
    /// </summary>
    public required bool Success { get; set; }

    /// <summary>
    /// The invoice ID
    /// </summary>
    public Guid InvoiceId { get; set; }

    /// <summary>
    /// The payment ID if successful
    /// </summary>
    public Guid? PaymentId { get; set; }

    /// <summary>
    /// Transaction ID from the payment provider
    /// </summary>
    public string? TransactionId { get; set; }

    /// <summary>
    /// Error message if the payment failed
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// URL to redirect to after successful payment (e.g., confirmation page)
    /// </summary>
    public string? RedirectUrl { get; set; }

    /// <summary>
    /// Whether post-purchase upsell offers are active for this invoice.
    /// Enables headless/SPA clients to route to post-purchase without parsing RedirectUrl.
    /// </summary>
    public bool HasPostPurchaseOffers { get; set; }

    /// <summary>
    /// Correlation ID for error tracking and support troubleshooting.
    /// Populated when Success is false.
    /// </summary>
    public string? CorrelationId { get; set; }

    /// <summary>
    /// Whether the payment method was saved for future use.
    /// Only true when SavePaymentMethod was requested and vaulting succeeded.
    /// </summary>
    public bool PaymentMethodSaved { get; set; }

    /// <summary>
    /// Provider payment status when additional action or async confirmation is needed (e.g., "requiresAction", "pending").
    /// </summary>
    public string? Status { get; set; }

    /// <summary>
    /// Checkout translation key for the error message. Null when the message has no translation.
    /// </summary>
    public string? ErrorMessageKey { get; set; }

    /// <summary>
    /// Whether nothing was charged for this idempotency key and nothing will be. Only then does paying again need a new
    /// key. In all other failures keep the key: a new one could charge the shopper twice.
    /// </summary>
    public bool IsPaymentAttemptOver { get; set; }

    /// <summary>
    /// Additional client action required to complete payment (e.g., 3D Secure challenge).
    /// </summary>
    public PaymentActionRequiredDto? ActionRequired { get; set; }

    /// <summary>
    /// What the order costs, when it was refused because the page showed another total. Show it, and send it as
    /// <c>orderTotalShown</c> when the shopper pays again.
    /// </summary>
    public decimal? OrderTotal { get; set; }

    /// <summary>
    /// The currency of <see cref="OrderTotal"/>. Send it as <c>orderCurrencyShown</c>.
    /// </summary>
    public string? OrderCurrency { get; set; }

    /// <summary>
    /// <see cref="OrderTotal"/> as text, with its currency.
    /// </summary>
    public string? FormattedTotal { get; set; }
}
