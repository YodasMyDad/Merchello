namespace Merchello.Core.Customers.Models;

/// <summary>
/// Aggregated metrics for a customer used in segment criteria evaluation.
/// </summary>
public class CustomerMetrics
{
    // Order metrics

    /// <summary>
    /// Total number of completed orders.
    /// </summary>
    public int OrderCount { get; set; }

    /// <summary>
    /// Total lifetime spend amount, without what was paid for gift cards.
    /// </summary>
    public decimal TotalSpend { get; set; }

    /// <summary>
    /// Number of orders whose spend could be converted to the target reporting currency. Orders with only gift cards have no
    /// spend and are left out.
    /// When null, <see cref="OrderCount"/> is used as the <see cref="AverageOrderValue"/> denominator.
    /// </summary>
    public int? ConvertibleOrderCount { get; set; }

    /// <summary>
    /// Average order value (TotalSpend / effective order count).
    /// </summary>
    public decimal AverageOrderValue
    {
        get
        {
            var denominator = ConvertibleOrderCount ?? OrderCount;
            return denominator > 0 ? TotalSpend / denominator : 0;
        }
    }

    /// <summary>
    /// Date of the first order (UTC).
    /// </summary>
    public DateTime? FirstOrderDate { get; set; }

    /// <summary>
    /// Date of the most recent order (UTC).
    /// </summary>
    public DateTime? LastOrderDate { get; set; }

    /// <summary>
    /// Days since the last order (null if no orders).
    /// </summary>
    public int? DaysSinceLastOrder { get; set; }

    // Customer properties

    /// <summary>
    /// Date the customer account was created (UTC).
    /// </summary>
    public DateTime? DateCreated { get; set; }

    /// <summary>
    /// Customer's email address.
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// Customer's country (from most recent invoice billing address, falling back to saved addresses).
    /// </summary>
    public string? Country { get; set; }

    /// <summary>
    /// Customer's ISO 2-letter country code (from most recent invoice billing/shipping address or saved addresses).
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Customer's tags.
    /// </summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Whether the customer has opted in to receive marketing communications.
    /// </summary>
    public bool AcceptsMarketing { get; set; }

    /// <summary>
    /// Whether the customer is marked tax-exempt.
    /// </summary>
    public bool TaxExempt { get; set; }

    /// <summary>
    /// Whether the customer has approved account payment terms.
    /// </summary>
    public bool HasAccountTerms { get; set; }

    /// <summary>
    /// Whether the customer is flagged for manual review.
    /// </summary>
    public bool IsFlagged { get; set; }

    /// <summary>
    /// Whether the customer is linked to a registered Umbraco member account (false for guests).
    /// </summary>
    public bool IsRegisteredMember { get; set; }

    /// <summary>
    /// Customer's preferred culture code (e.g., "en-GB").
    /// </summary>
    public string? PreferredCulture { get; set; }

    /// <summary>
    /// Whether the customer has at least one active, trialing, or past-due non-paused subscription.
    /// </summary>
    public bool HasActiveSubscription { get; set; }

    /// <summary>
    /// Whether the customer has an unconverted abandoned checkout.
    /// </summary>
    public bool HasAbandonedCheckout { get; set; }

    /// <summary>
    /// Distinct purchased Product IDs and ProductRoot IDs across non-deleted, non-cancelled invoices.
    /// </summary>
    public HashSet<Guid> PurchasedProductIds { get; set; } = [];

    /// <summary>
    /// Distinct purchased SKUs across non-deleted, non-cancelled invoices.
    /// </summary>
    public HashSet<string> PurchasedSkus { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Distinct collection IDs of purchased products across non-deleted, non-cancelled invoices.
    /// </summary>
    public HashSet<Guid> PurchasedCollectionIds { get; set; } = [];

    /// <summary>
    /// Distinct presentment currency codes used across non-deleted, non-cancelled invoices.
    /// </summary>
    public HashSet<string> OrderCurrencies { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Distinct sales channels used across non-deleted, non-cancelled invoices.
    /// </summary>
    public HashSet<string> OrderChannels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
