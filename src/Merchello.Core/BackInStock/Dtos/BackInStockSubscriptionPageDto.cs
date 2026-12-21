using Merchello.Core.Shared.Models;

namespace Merchello.Core.BackInStock.Dtos;

/// <summary>
/// Concrete paginated list DTO for OpenAPI compatibility (never return closed generic PaginatedList&lt;T&gt; directly from controllers).
/// </summary>
public class BackInStockSubscriptionPageDto : PaginatedList<BackInStockSubscriptionDto>
{
    public BackInStockSubscriptionPageDto() : base([], 0, 1, 50)
    {
    }

    public BackInStockSubscriptionPageDto(
        List<BackInStockSubscriptionDto> items,
        int totalItems,
        int pageIndex,
        int pageSize) : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
