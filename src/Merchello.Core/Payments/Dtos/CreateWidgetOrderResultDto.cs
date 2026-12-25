namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Response from creating a widget order.
/// Used by providers implementing the create-order/capture pattern.
/// </summary>
public class CreateWidgetOrderResultDto
{
    /// <summary>
    /// Whether the order was created successfully.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// The provider-specific order ID to return to the SDK.
    /// </summary>
    public string? OrderId { get; set; }

    /// <summary>
    /// The Merchello invoice ID created or reused for this widget order.
    /// Pass this back to capture-order when completing payment.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// Error message if creation failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Checkout translation key for <see cref="ErrorMessage"/>, when there is one.
    /// </summary>
    public string? ErrorMessageKey { get; set; }

    /// <summary>
    /// The new total, when the order was refused because the shopper has not seen it.
    /// </summary>
    public string? FormattedTotal { get; set; }

    /// <summary>
    /// Correlation ID for error tracking and support troubleshooting.
    /// Populated when Success is false.
    /// </summary>
    public string? CorrelationId { get; set; }

    /// <summary>
    /// Optional provider SDK configuration returned from session creation (e.g. checkoutUrl, sourceIdentifier).
    /// </summary>
    public Dictionary<string, object>? SdkConfiguration { get; set; }

    /// <summary>
    /// Optional redirect URL when a widget provider switches to a redirect-based vault setup flow (e.g. PayPal $0 free trial).
    /// </summary>
    public string? RedirectUrl { get; set; }

    /// <summary>
    /// What the order costs, when it was refused because the page showed another total. Show it, and send it as
    /// <c>orderTotalShown</c> when the shopper pays again.
    /// </summary>
    public decimal? OrderTotal { get; set; }

    /// <summary>
    /// The currency of <see cref="OrderTotal"/>. Send it as <c>orderCurrencyShown</c>.
    /// </summary>
    public string? OrderCurrency { get; set; }
}
