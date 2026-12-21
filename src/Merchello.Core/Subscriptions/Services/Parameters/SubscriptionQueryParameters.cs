using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Services.Parameters;

public class SubscriptionQueryParameters
{
    public SubscriptionStatus? Status { get; init; }
    public string? PaymentProviderAlias { get; init; }
    public Guid? CustomerId { get; init; }
    public string? Search { get; init; }
    public bool CanSearchCustomerEmail { get; init; } = true;
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}
