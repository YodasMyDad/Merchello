using Merchello.Core.Shared.Models;

namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// Concrete paginated list type for OpenAPI schema hygiene (never return closed generic PaginatedList&lt;T&gt;).
/// </summary>
public class SubscriptionPageDto : PaginatedList<SubscriptionListItemDto>
{
    public SubscriptionPageDto()
    {
    }

    public SubscriptionPageDto(List<SubscriptionListItemDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
