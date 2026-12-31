namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to create a widget order for payment flows that use the create-order/capture pattern.
/// Used by providers like PayPal, Klarna, and other BNPL solutions.
/// </summary>
public class CreateWidgetOrderDto
{
    /// <summary>
    /// The payment session ID from the payment session creation.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// Optional method alias to use for the payment.
    /// If not provided, defaults to the provider's primary method.
    /// </summary>
    public string? MethodAlias { get; set; }

    // =====================================================
    // Vaulted Payments
    // =====================================================

    /// <summary>
    /// Whether to request vaulting during session creation (provider-specific).
    /// </summary>
    public bool SavePaymentMethod { get; set; }

    /// <summary>
    /// Optional return URL for headless/SPA storefronts overriding the default /checkout/return path.
    /// </summary>
    public string? ReturnUrl { get; set; }

    /// <summary>
    /// Optional cancel URL for headless/SPA storefronts overriding the default /checkout/cancel path.
    /// </summary>
    public string? CancelUrl { get; set; }

    /// <summary>
    /// Whether the customer accepted the store's order terms and conditions.
    /// Required when a widget method dynamically switches to a redirect vault setup flow.
    /// </summary>
    public bool? AcceptedTerms { get; set; }

    /// <summary>
    /// Whether the customer accepted recurring subscription billing terms.
    /// Required when a widget method dynamically switches to a redirect vault setup flow for subscriptions.
    /// </summary>
    public bool? AcceptedRecurringBilling { get; set; }

    /// <summary>
    /// The order total that the page shows, before gift cards. When the order costs another amount, nothing is charged and
    /// the response has the new total. Optional: without it the total is not checked.
    /// </summary>
    public decimal? OrderTotalShown { get; set; }

    /// <summary>
    /// The currency of <see cref="OrderTotalShown"/>.
    /// </summary>
    public string? OrderCurrencyShown { get; set; }
}
