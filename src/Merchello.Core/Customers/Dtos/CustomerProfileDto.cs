using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

public class CustomerProfileDto
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Whether the account holder used a link that was sent to this address. Until then the account does not show orders
    /// that were placed with the address without signing in. Says nothing about whether there are any.
    /// </summary>
    public bool IsEmailConfirmed { get; set; }

    /// <summary>
    /// Whether the emailed link can confirm this address. Not when the member signs in with another address than the one
    /// of the customer record: the link goes to the address of the member.
    /// </summary>
    public bool CanConfirmEmail { get; set; } = true;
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
