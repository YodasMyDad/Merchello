using Merchello.Core.Shared.Models;

namespace Merchello.Core.Seo.Dtos;

public class UrlRedirectPageDto : PaginatedList<UrlRedirectListItemDto>
{
    public UrlRedirectPageDto()
    {
    }

    public UrlRedirectPageDto(List<UrlRedirectListItemDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
