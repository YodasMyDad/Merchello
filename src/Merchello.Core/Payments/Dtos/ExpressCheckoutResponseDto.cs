namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Response from processing an express checkout payment.
/// </summary>
public class ExpressCheckoutResponseDto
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
    /// The localisation key of <see cref="ErrorMessage"/>, when it has one.
    /// </summary>
    public string? ErrorMessageKey { get; set; }

    /// <summary>
    /// The total for the address in the wallet, when the payment was refused because the shopper had not seen it.
    /// </summary>
    public string? FormattedTotal { get; set; }

    /// <summary>
    /// The amount of <see cref="FormattedTotal"/>. Show it in the wallet before the shopper pays again.
    /// </summary>
    public decimal? Total { get; set; }

    /// <summary>
    /// The currency (ISO 4217) of <see cref="Total"/>.
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Error code from the provider (if any).
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>
    /// The invoice ID created for this order.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// The payment ID if payment was recorded.
    /// </summary>
    public Guid? PaymentId { get; set; }

    /// <summary>
    /// The transaction ID from the payment provider.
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
    /// Payment status (completed, pending, failed).
    /// </summary>
    public string? Status { get; set; }

    /// <summary>
    /// Correlation ID for error tracking and support troubleshooting.
    /// Populated when Success is false.
    /// </summary>
    public string? CorrelationId { get; set; }
}
