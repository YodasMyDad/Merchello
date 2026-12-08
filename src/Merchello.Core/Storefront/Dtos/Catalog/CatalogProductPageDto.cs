using Merchello.Core.Shared.Models;

namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Concrete paginated catalog product list response for collision-free OpenAPI schema generation (P5.4).
/// </summary>
public class CatalogProductPageDto : PaginatedList<CatalogProductSummaryDto>
{
    public CatalogProductPageDto() : base([], 0, 1, 24)
    {
    }

    public CatalogProductPageDto(List<CatalogProductSummaryDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
