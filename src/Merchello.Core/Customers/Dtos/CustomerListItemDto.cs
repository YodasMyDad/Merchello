using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Customer list item for the admin backoffice grid view
/// </summary>
public class CustomerListItemDto
{
    public Guid Id { get; set; }

    public string Email { get; set; } = string.Empty;

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Phone { get; set; }

    public string? Notes { get; set; }

    public bool TaxExempt { get; set; }

    /// <summary>
    /// Optional tax exemption certificate number or VAT ID.
    /// </summary>
    public string? TaxExemptionNumber { get; set; }

    /// <summary>
    /// Optional preferred customer culture code (e.g., "en-GB", "da-DK") used for localized emails and storefront defaults.
    /// </summary>
    public string? PreferredCulture { get; set; }

    /// <summary>
    /// Optional linked Umbraco Member key
    /// </summary>
    public Guid? MemberKey { get; set; }

    public DateTime DateCreated { get; set; }

    public int OrderCount { get; set; }

    /// <summary>
    /// Lifetime spend (LTV) across non-deleted, non-cancelled invoices in store currency.
    /// </summary>
    public decimal TotalSpend { get; set; }

    /// <summary>
    /// Average order value (TotalSpend / OrderCount) in store currency.
    /// </summary>
    public decimal AverageOrderValue { get; set; }

    /// <summary>
    /// Resolved currency code used to format TotalSpend and AverageOrderValue.
    /// </summary>
    public string? CurrencyCode { get; set; }

    /// <summary>
    /// UTC timestamp of the customer's most recent non-deleted, non-cancelled order.
    /// </summary>
    public DateTime? LastOrderDate { get; set; }

    /// <summary>
    /// Primary ISO 2-letter country code (latest invoice billing/shipping address, falling back to saved addresses).
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Primary country name.
    /// </summary>
    public string? Country { get; set; }

    /// <summary>
    /// Primary city/town for quick location display.
    /// </summary>
    public string? TownCity { get; set; }

    /// <summary>
    /// Tags assigned to this customer
    /// </summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Flag to identify problem customers requiring attention
    /// </summary>
    public bool IsFlagged { get; set; }

    /// <summary>
    /// Whether the customer has opted in to receive marketing communications
    /// </summary>
    public bool AcceptsMarketing { get; set; }

    /// <summary>
    /// UTC timestamp when marketing consent was last explicitly updated.
    /// </summary>
    public DateTime? AcceptsMarketingUpdatedAtUtc { get; set; }

    /// <summary>
    /// Source of the last marketing consent update (e.g., "checkout", "backoffice", "abandoned_checkout_unsubscribe").
    /// </summary>
    public string? MarketingConsentSource { get; set; }

    /// <summary>
    /// Opt-in confirmation level for marketing consent.
    /// </summary>
    public MarketingOptInLevel MarketingOptInLevel { get; set; }

    /// <summary>
    /// Whether this customer can order on account with payment terms
    /// </summary>
    public bool HasAccountTerms { get; set; }

    /// <summary>
    /// Payment terms in days (e.g., 30 for Net 30)
    /// </summary>
    public int? PaymentTermsDays { get; set; }

    /// <summary>
    /// Optional credit limit for the customer
    /// </summary>
    public decimal? CreditLimit { get; set; }

    /// <summary>
    /// Whether this customer has been anonymized for GDPR / privacy compliance.
    /// </summary>
    public bool IsAnonymized { get; set; }

    /// <summary>
    /// UTC timestamp when the customer was anonymized, if applicable.
    /// </summary>
    public DateTime? DateAnonymizedUtc { get; set; }

    /// <summary>
    /// UTC timestamp when a migrated/unlinked account activation invitation email was last sent, if any.
    /// </summary>
    public DateTime? AccountActivationInviteSentAtUtc { get; set; }

    /// <summary>
    /// UTC timestamp when the customer completed account activation via an invitation link, if applicable.
    /// </summary>
    public DateTime? AccountActivatedAtUtc { get; set; }
}
