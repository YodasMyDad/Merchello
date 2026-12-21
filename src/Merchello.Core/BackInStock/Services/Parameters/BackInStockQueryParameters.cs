using Merchello.Core.BackInStock.Models;

namespace Merchello.Core.BackInStock.Services.Parameters;

public class BackInStockQueryParameters
{
    public BackInStockSubscriptionStatus? Status { get; init; }
    public Guid? ProductId { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
