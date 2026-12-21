using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

public class CustomerProfileDto
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public bool AcceptsMarketing { get; set; }
    public DateTime? AcceptsMarketingUpdatedAtUtc { get; set; }
    public string? MarketingConsentSource { get; set; }
    public MarketingOptInLevel MarketingOptInLevel { get; set; }
    public DateTime DateCreated { get; set; }
    public int OrderCount { get; set; }
    public decimal TotalSpent { get; set; }
    public string FormattedTotalSpent { get; set; } = string.Empty;
}
