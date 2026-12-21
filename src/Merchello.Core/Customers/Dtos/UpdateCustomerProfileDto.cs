namespace Merchello.Core.Customers.Dtos;

public class UpdateCustomerProfileDto
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public bool? AcceptsMarketing { get; set; }
    public bool? CancelPendingMarketingConfirmation { get; set; }
}
