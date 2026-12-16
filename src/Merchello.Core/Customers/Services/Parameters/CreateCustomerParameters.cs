using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for creating a new customer.
/// </summary>
public class CreateCustomerParameters
{
    /// <summary>
    /// Email address (required, must be unique)
    /// </summary>
    public required string Email { get; set; }

    /// <summary>
    /// Optional Umbraco Member key for account linking
    /// </summary>
    public Guid? MemberKey { get; set; }

    /// <summary>
    /// Customer's first name
    /// </summary>
    public string? FirstName { get; set; }

    /// <summary>
    /// Customer's last name
    /// </summary>
    public string? LastName { get; set; }

    /// <summary>
    /// Whether the customer is tax-exempt.
    /// </summary>
    public bool TaxExempt { get; set; }

    /// <summary>
    /// Optional tax exemption certificate number or VAT ID.
    /// </summary>
    public string? TaxExemptionNumber { get; set; }

    /// <summary>
    /// Optional preferred customer culture code (e.g., "en-GB", "da-DK").
    /// </summary>
    public string? PreferredCulture { get; set; }

    /// <summary>
    /// Optional primary phone number.
    /// </summary>
    public string? Phone { get; set; }

    /// <summary>
    /// Optional internal merchant notes.
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// Optional list of customer tags.
    /// </summary>
    public List<string>? Tags { get; set; }

    /// <summary>
    /// Whether the customer is flagged for merchant attention.
    /// </summary>
    public bool IsFlagged { get; set; }

    /// <summary>
    /// Whether the customer has opted into marketing communications.
    /// </summary>
    public bool AcceptsMarketing { get; set; }

    /// <summary>
    /// Optional audit source for marketing consent (e.g., "backoffice", "api").
    /// </summary>
    public string? MarketingConsentSource { get; set; }

    /// <summary>
    /// Optional marketing opt-in level. Defaults to <see cref="Models.MarketingOptInLevel.SingleOptIn"/>
    /// when <see cref="AcceptsMarketing"/> is <c>true</c>.
    /// </summary>
    public MarketingOptInLevel? MarketingOptInLevel { get; set; }

    /// <summary>
    /// Whether this customer can order on account with payment terms.
    /// </summary>
    public bool HasAccountTerms { get; set; }

    /// <summary>
    /// Payment terms in days (1-365) when <see cref="HasAccountTerms"/> is enabled.
    /// </summary>
    public int? PaymentTermsDays { get; set; }

    /// <summary>
    /// Optional soft credit limit in store currency.
    /// </summary>
    public decimal? CreditLimit { get; set; }
}
