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
    /// Optional linked Umbraco Member key
    /// </summary>
    public Guid? MemberKey { get; set; }

    public DateTime DateCreated { get; set; }

    public int OrderCount { get; set; }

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
}
