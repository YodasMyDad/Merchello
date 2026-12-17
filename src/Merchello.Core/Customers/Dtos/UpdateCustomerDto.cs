namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// DTO for updating a customer
/// </summary>
public class UpdateCustomerDto
{
    /// <summary>
    /// Customer's email address. Must be unique across all customers.
    /// </summary>
    public string? Email { get; set; }

    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Phone { get; set; }
    public string? Notes { get; set; }
    public bool? TaxExempt { get; set; }

    /// <summary>
    /// Optional tax exemption certificate number or VAT ID. Null = unchanged; empty string or ClearTaxExemptionNumber clears it.
    /// </summary>
    public string? TaxExemptionNumber { get; set; }

    /// <summary>
    /// When true, explicitly clears the TaxExemptionNumber (sets to null).
    /// </summary>
    public bool ClearTaxExemptionNumber { get; set; }

    /// <summary>
    /// Optional preferred customer culture code (e.g., "en-GB", "da-DK"). Null = unchanged; empty string or ClearPreferredCulture clears it.
    /// </summary>
    public string? PreferredCulture { get; set; }

    /// <summary>
    /// When true, explicitly clears the PreferredCulture (sets to null).
    /// </summary>
    public bool ClearPreferredCulture { get; set; }

    /// <summary>
    /// Optional Umbraco Member key to link to this customer.
    /// Pass null to clear the link, or omit to leave unchanged.
    /// </summary>
    public Guid? MemberKey { get; set; }

    /// <summary>
    /// When true, explicitly clears the MemberKey (sets to null).
    /// This differentiates between "not provided" and "set to null".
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
    /// When true, explicitly cancels a pending marketing double-opt-in confirmation.
    /// </summary>
    public bool? CancelPendingMarketingConfirmation { get; set; }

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
