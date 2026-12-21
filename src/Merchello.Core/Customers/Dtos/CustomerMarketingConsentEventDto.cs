namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// A chronological marketing consent audit event for a customer.
/// </summary>
public class CustomerMarketingConsentEventDto
{
    public Guid Id { get; set; }
    public DateTime DateCreated { get; set; }
    public string? ActionDescription { get; set; }
    public bool? PreviousAcceptsMarketing { get; set; }
    public bool? NewAcceptsMarketing { get; set; }
    public string? PreviousOptInLevel { get; set; }
    public string? NewOptInLevel { get; set; }
    public string? ConsentSource { get; set; }
    public string? UserName { get; set; }
}
