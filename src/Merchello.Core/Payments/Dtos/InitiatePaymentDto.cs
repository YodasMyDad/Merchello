namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to initiate a payment
/// </summary>
public class InitiatePaymentDto
{
    /// <summary>
    /// The payment provider alias to use (e.g., "stripe", "braintree")
    /// </summary>
    public required string ProviderAlias { get; set; }

    /// <summary>
    /// The payment method alias within the provider (e.g., "cards", "applepay", "paypal").
    /// Optional - if not specified, uses the provider's default method.
    /// </summary>
    public string? MethodAlias { get; set; }

    /// <summary>
    /// URL to redirect to after successful payment
    /// </summary>
    public required string ReturnUrl { get; set; }

    /// <summary>
    /// URL to redirect to if payment is cancelled
    /// </summary>
    public required string CancelUrl { get; set; }

    // =====================================================
    // Vaulted Payments
    // =====================================================

    /// <summary>
    /// Whether to request vaulting during session creation (provider-specific).
    /// </summary>
    public bool SavePaymentMethod { get; set; }

    /// <summary>
    /// Whether the customer accepted store order terms (enforced server-side when required).
    /// </summary>
    public bool? AcceptedTerms { get; set; }

    /// <summary>
    /// Whether the customer authorized recurring billing (enforced server-side when basket contains subscriptions).
    /// </summary>
    public bool? AcceptedRecurringBilling { get; set; }

    /// <summary>
    /// The <c>quoteTotal</c> of the basket that the page shows. A quote is only paid when its total is still this one.
    /// Optional: without it the last total that this browser was sent counts.
    /// </summary>
    public decimal? QuoteTotalShown { get; set; }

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
