using Merchello.Core.Shared.Models;

namespace Merchello.Core.DraftOrders.Dtos;

public class DraftOrderPageDto : PaginatedList<DraftOrderListItemDto>
{
    public DraftOrderPageDto()
    {
    }

    public DraftOrderPageDto(List<DraftOrderListItemDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
