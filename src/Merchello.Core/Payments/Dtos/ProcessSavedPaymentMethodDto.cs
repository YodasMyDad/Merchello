namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to process a payment using a saved payment method.
/// </summary>
public class ProcessSavedPaymentMethodDto
{
    /// <summary>
    /// Optional invoice ID to process payment for.
    /// When omitted or empty, Merchello creates or reuses an unpaid invoice from the active basket and checkout session.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// The saved payment method ID to use.
    /// </summary>
    public required Guid SavedPaymentMethodId { get; set; }

    /// <summary>
    /// Optional idempotency key to prevent duplicate charges.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// Whether the customer accepted store order terms (enforced server-side when required).
    /// </summary>
    public bool? AcceptedTerms { get; set; }

    /// <summary>
    /// Whether the customer authorized recurring billing (enforced server-side when order contains subscriptions).
    /// </summary>
    public bool? AcceptedRecurringBilling { get; set; }

    /// <summary>
    /// Optional provider payment intent/transaction ID confirmed on-session after a 3DS / SCA RequiresAction challenge.
    /// </summary>
    public string? ConfirmedPaymentIntentId { get; set; }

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
