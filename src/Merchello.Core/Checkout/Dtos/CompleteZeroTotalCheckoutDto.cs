namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Optional request body for completing a zero-value ($0.00) checkout order.
/// </summary>
public class CompleteZeroTotalCheckoutDto
{
    /// <summary>
    /// Optional client-generated idempotency key to prevent duplicate submissions.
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
}
