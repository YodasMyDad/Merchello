using Merchello.Core.BackInStock.Models;

namespace Merchello.Core.BackInStock.Services.Parameters;

public class BackInStockQueryParameters
{
    public BackInStockSubscriptionStatus? Status { get; init; }
    public Guid? ProductId { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Search { get; init; }

    /// <summary>When false, <see cref="Search"/> only looks at the product, so it does not tell who is waiting.</summary>
    public bool CanSearchCustomerEmail { get; init; } = true;

    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
