using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Services.Parameters;

public class ImportCustomerCreationParameters
{
    public required string Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Phone { get; set; }
    public string? Notes { get; set; }
    public bool TaxExempt { get; set; }
    public string? TaxExemptionNumber { get; set; }
    public string? PreferredCulture { get; set; }
    public bool AcceptsMarketing { get; set; }
    public DateTime? AcceptsMarketingUpdatedAtUtc { get; set; }
    public string? MarketingConsentSource { get; set; }
    public MarketingOptInLevel? MarketingOptInLevel { get; set; }
    public bool IsFlagged { get; set; }
    public List<string>? Tags { get; set; }
    public Dictionary<string, object>? ExtendedData { get; set; }
    public DateTime? DateCreatedUtc { get; set; }
    public DateTime? DateUpdatedUtc { get; set; }
}
