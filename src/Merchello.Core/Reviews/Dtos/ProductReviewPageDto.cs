using Merchello.Core.Shared.Models;

namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Concrete paginated page of storefront product reviews (avoids OpenAPI generic schema collisions).
/// </summary>
public class ProductReviewPageDto : PaginatedList<ProductReviewDto>
{
    public ProductReviewPageDto() : base([], 0, 1, 10)
    {
    }

    public ProductReviewPageDto(List<ProductReviewDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
