namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Payment return/cancel result
/// </summary>
public class PaymentReturnResultDto
{
    /// <summary>
    /// Whether the payment was successful
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Status message
    /// </summary>
    public string? Message { get; set; }

    /// <summary>
    /// Invoice ID if available
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// Payment ID if payment was recorded
    /// </summary>
    public Guid? PaymentId { get; set; }

    /// <summary>
    /// Optional redirect URL (e.g., post-purchase upsell or order confirmation)
    /// </summary>
    public string? RedirectUrl { get; set; }

    /// <summary>
    /// Whether post-purchase upsell offers are active for this invoice.
    /// Enables headless/SPA clients to route to post-purchase without parsing RedirectUrl.
    /// </summary>
    public bool HasPostPurchaseOffers { get; set; }

    /// <summary>
    /// Whether this browser could not be matched with the order, so the answer tells nothing about it. It does not mean that
    /// the payment failed: do not offer to pay again.
    /// </summary>
    public bool IsUnknownVisitor { get; set; }
}
