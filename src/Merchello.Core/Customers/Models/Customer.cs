using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace Merchello.Core.Customers.Models;

/// <summary>
/// Represents a customer in the Merchello ecommerce system.
/// Customers are automatically created during checkout based on email.
/// </summary>
public class Customer
{
    /// <summary>
    /// Unique identifier for the customer
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Customer's email address - primary identifier for matching customers.
    /// Must be unique and is used to match returning customers during checkout.
    /// </summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Optional link to Umbraco Member for logged-in account scenarios.
    /// When set, allows Customer to be linked to a member account for login.
    /// </summary>
    public Guid? MemberKey { get; set; }

    /// <summary>
    /// Customer's first name (captured from first invoice billing address)
    /// </summary>
    public string? FirstName { get; set; }

    /// <summary>
    /// Customer's last name (captured from first invoice billing address)
    /// </summary>
    public string? LastName { get; set; }

    /// <summary>
    /// Optional primary phone number for the customer.
    /// </summary>
    public string? Phone { get; set; }

    /// <summary>
    /// Optional internal merchant notes about this customer.
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// Whether this customer is marked tax-exempt.
    /// </summary>
    public bool TaxExempt { get; set; }

    /// <summary>
    /// Optional tax exemption certificate number or VAT ID for tax-exempt B2B customers.
    /// Forwarded to tax providers (e.g., Avalara AvaTax exemptionNo) during tax calculation.
    /// </summary>
    public string? TaxExemptionNumber { get; set; }

    /// <summary>
    /// Optional preferred customer culture code (e.g., "en-GB", "da-DK") used for localized emails and storefront defaults (P4.3).
    /// </summary>
    public string? PreferredCulture { get; set; }

    /// <summary>
    /// General-purpose extended data (external IDs, SMS/WhatsApp consent, migration metadata).
    /// </summary>
    public Dictionary<string, object> ExtendedData { get; set; } = [];

    /// <summary>
    /// Date the customer record was created (UTC)
    /// </summary>
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Date the customer record was last updated (UTC)
    /// </summary>
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Flag to identify problem customers requiring attention.
    /// </summary>
    public bool IsFlagged { get; set; }

    /// <summary>
    /// Whether the customer has opted in to receive marketing communications.
    /// </summary>
    public bool AcceptsMarketing { get; set; }

    /// <summary>
    /// UTC timestamp when <see cref="AcceptsMarketing"/> or <see cref="MarketingOptInLevel"/>
    /// was last explicitly updated (GDPR / PECR consent audit trail).
    /// Null for legacy rows created before consent auditing was tracked.
    /// </summary>
    public DateTime? AcceptsMarketingUpdatedAtUtc { get; set; }

    /// <summary>
    /// Source of the last marketing consent update (e.g., "checkout", "express_checkout",
    /// "account_portal", "backoffice", "abandoned_checkout_unsubscribe", "double_opt_in_confirmation").
    /// </summary>
    public string? MarketingConsentSource { get; set; }

    /// <summary>
    /// Opt-in confirmation level for marketing communications (SingleOptIn, ConfirmedOptIn, PendingConfirmation, or Unknown).
    /// </summary>
    public MarketingOptInLevel MarketingOptInLevel { get; set; } = MarketingOptInLevel.Unknown;

    /// <summary>
    /// Whether this customer can order on account with payment terms.
    /// When true, invoices will have DueDate set based on PaymentTermsDays.
    /// </summary>
    public bool HasAccountTerms { get; set; }

    /// <summary>
    /// Payment terms in days (e.g., 30 for Net 30, 60 for Net 60).
    /// Only applies when HasAccountTerms is true.
    /// </summary>
    public int? PaymentTermsDays { get; set; }

    /// <summary>
    /// Optional credit limit for the customer's outstanding balance.
    /// Soft warning only - orders still proceed if exceeded.
    /// </summary>
    public decimal? CreditLimit { get; set; }

    /// <summary>
    /// Navigation property: Tags assigned to this customer.
    /// Used for categorization and segment criteria matching.
    /// </summary>
    public string? TagsJson { get; set; }

    /// <summary>
    /// Whether this customer record has been anonymized under GDPR / right-to-erasure compliance.
    /// Anonymized stubs preserve accounting/tax ledger foreign keys with zero PII.
    /// </summary>
    public bool IsAnonymized { get; set; }

    /// <summary>
    /// UTC timestamp when the customer record was anonymized, if applicable.
    /// </summary>
    public DateTime? DateAnonymizedUtc { get; set; }

    /// <summary>
    /// Identifier or username of the operator who executed anonymization.
    /// </summary>
    public string? AnonymizedBy { get; set; }

    /// <summary>
    /// Navigation property: Invoices for this customer
    /// </summary>
    public virtual ICollection<Invoice>? Invoices { get; set; }

    /// <summary>
    /// Navigation property: Saved payment methods for this customer (vaulted at payment providers).
    /// </summary>
    public virtual ICollection<SavedPaymentMethod>? SavedPaymentMethods { get; set; }

    [NotMapped]
    public List<string> Tags =>
        string.IsNullOrEmpty(TagsJson) ? [] :
        JsonSerializer.Deserialize<List<string>>(TagsJson) ?? [];

    public void SetTags(List<string>? tags) =>
        TagsJson = tags is { Count: > 0 } ? JsonSerializer.Serialize(tags) : null;
}
