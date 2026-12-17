using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for updating an existing customer.
/// </summary>
public class UpdateCustomerParameters
{
    /// <summary>
    /// Customer ID (required)
    /// </summary>
    public required Guid Id { get; set; }

    /// <summary>
    /// Customer's email address. Must be unique across all customers.
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// Customer's first name
    /// </summary>
    public string? FirstName { get; set; }

    /// <summary>
    /// Customer's last name
    /// </summary>
    public string? LastName { get; set; }

    /// <summary>
    /// Customer's primary phone number
    /// </summary>
    public string? Phone { get; set; }

    /// <summary>
    /// Internal merchant notes about the customer
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// Whether the customer is tax-exempt. Null = unchanged.
    /// </summary>
    public bool? TaxExempt { get; set; }

    /// <summary>
    /// Optional tax exemption certificate number or VAT ID. Null = unchanged; whitespace clears it.
    /// </summary>
    public string? TaxExemptionNumber { get; set; }

    /// <summary>
    /// When true, explicitly clears the TaxExemptionNumber (sets to null).
    /// </summary>
    public bool ClearTaxExemptionNumber { get; set; }

    /// <summary>
    /// Optional preferred customer culture code (e.g., "en-GB", "da-DK"). Null = unchanged; whitespace clears it.
    /// </summary>
    public string? PreferredCulture { get; set; }

    /// <summary>
    /// When true, explicitly clears the PreferredCulture (sets to null).
    /// </summary>
    public bool ClearPreferredCulture { get; set; }

    /// <summary>
    /// Optional Umbraco Member key for account linking.
    /// Set to a value to link, or use ClearMemberKey to unlink.
    /// </summary>
    public Guid? MemberKey { get; set; }

    /// <summary>
    /// When true, clears the MemberKey (unlinks from member).
    /// </summary>
    public bool ClearMemberKey { get; set; }

    /// <summary>
    /// Tags to assign to this customer. Replaces all existing tags.
    /// </summary>
    public List<string>? Tags { get; set; }

    /// <summary>
    /// Flag to identify problem customers. Null = unchanged.
    /// </summary>
    public bool? IsFlagged { get; set; }

    /// <summary>
    /// Whether the customer accepts marketing. Null = unchanged.
    /// </summary>
    public bool? AcceptsMarketing { get; set; }

    /// <summary>
    /// Optional audit source for marketing consent changes (e.g., "backoffice", "account_portal").
    /// </summary>
    public string? MarketingConsentSource { get; set; }

    /// <summary>
    /// Optional explicit opt-in level when updating marketing consent.
    /// </summary>
    public MarketingOptInLevel? MarketingOptInLevel { get; set; }

    /// <summary>
    /// When true and the store requires marketing double opt-in, opting in via this update
    /// records PendingConfirmation and triggers a confirmation email.
    /// </summary>
    public bool HonorDoubleOptIn { get; set; }

    /// <summary>
    /// When true, explicitly cancels a pending marketing double-opt-in confirmation and resets
    /// <see cref="MarketingOptInLevel"/> to <see cref="MarketingOptInLevel.Unknown"/>.
    /// </summary>
    public bool CancelPendingMarketingConfirmation { get; set; }

    /// <summary>
    /// Whether this customer can order on account with payment terms. Null = unchanged.
    /// </summary>
    public bool? HasAccountTerms { get; set; }

    /// <summary>
    /// Payment terms in days (e.g., 30 for Net 30). Null = unchanged.
    /// Use ClearPaymentTermsDays to explicitly remove.
    /// </summary>
    public int? PaymentTermsDays { get; set; }

    /// <summary>
    /// When true, clears the PaymentTermsDays (sets to null).
    /// </summary>
    public bool ClearPaymentTermsDays { get; set; }

    /// <summary>
    /// Credit limit for the customer. Null = unchanged.
    /// Use ClearCreditLimit to explicitly remove.
    /// </summary>
    public decimal? CreditLimit { get; set; }

    /// <summary>
    /// When true, clears the CreditLimit (sets to null).
    /// </summary>
    public bool ClearCreditLimit { get; set; }
}
