namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to process a DirectForm payment (e.g., Purchase Order, Manual Payment).
/// Used when the payment method requires form data instead of a payment token.
/// </summary>
public class ProcessDirectPaymentDto
{
    /// <summary>
    /// The invoice ID to process payment for.
    /// Optional for DirectForm - invoice will be created if not provided.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// The payment provider alias (e.g., "manual")
    /// </summary>
    public required string ProviderAlias { get; set; }

    /// <summary>
    /// The payment method alias within the provider (e.g., "purchaseorder")
    /// </summary>
    public string? MethodAlias { get; set; }

    /// <summary>
    /// Form data from the DirectForm fields (key-value pairs matching CheckoutFormField.Key)
    /// </summary>
    public Dictionary<string, string>? FormData { get; set; }

    /// <summary>
    /// Optional idempotency key to prevent duplicate payment processing on retries.
    /// </summary>
    public string? IdempotencyKey { get; set; }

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
