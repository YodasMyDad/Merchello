using Merchello.Core.Shared.Models;

namespace Merchello.Core.Seo.Dtos;

public class ProductUrlHistoryPageDto : PaginatedList<ProductUrlHistoryItemDto>
{
    public ProductUrlHistoryPageDto()
    {
    }

    public ProductUrlHistoryPageDto(List<ProductUrlHistoryItemDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
