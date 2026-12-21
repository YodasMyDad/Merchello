using Merchello.Core.Shared.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Concrete paginated list DTO for products within a collection (prevents OpenAPI generic schema collisions).
/// </summary>
public class CollectionProductsPageDto : PaginatedList<CollectionProductItemDto>
{
    public CollectionProductsPageDto()
    {
    }

    public CollectionProductsPageDto(
        IEnumerable<CollectionProductItemDto> items,
        int totalItems,
        int pageIndex,
        int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
