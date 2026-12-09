using Merchello.Core.Shared.Models;

namespace Merchello.Core.GiftCards.Dtos;

public class GiftCardPageDto : PaginatedList<GiftCardListItemDto>
{
    public GiftCardPageDto()
    {
    }

    public GiftCardPageDto(List<GiftCardListItemDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
