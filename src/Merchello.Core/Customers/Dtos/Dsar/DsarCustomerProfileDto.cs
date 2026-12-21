using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Customer profile section in a GDPR DSAR export package.
/// </summary>
public class DsarCustomerProfileDto
{
    public Guid Id { get; set; }

    public string Email { get; set; } = string.Empty;

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Phone { get; set; }

    public string? PreferredCulture { get; set; }

    public bool AcceptsMarketing { get; set; }

    public DateTime? AcceptsMarketingUpdatedAtUtc { get; set; }

    public string? MarketingConsentSource { get; set; }

    public MarketingOptInLevel MarketingOptInLevel { get; set; }

    public bool TaxExempt { get; set; }

    public string? TaxExemptionNumber { get; set; }

    public bool HasAccountTerms { get; set; }

    public int? PaymentTermsDays { get; set; }

    public decimal? CreditLimit { get; set; }

    public Guid? MemberKey { get; set; }

    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Internal merchant notes — omitted (null) unless <c>includeInternalNotes=true</c> was explicitly requested.
    /// </summary>
    public string? InternalNotes { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime DateUpdatedUtc { get; set; }

    public Dictionary<string, object?> ExtendedData { get; set; } = [];
}
