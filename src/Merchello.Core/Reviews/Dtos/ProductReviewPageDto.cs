using System.Text.Json.Serialization;
using Merchello.Core.Reviews.Models;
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

    public ProductReviewPageDto(
        List<ProductReviewDto> items,
        int totalItems,
        int pageIndex,
        int pageSize,
        ReviewSortOrder sortBy)
        : base(items, totalItems, pageIndex, pageSize)
    {
        SortBy = sortBy;
    }

    /// <summary>
    /// The sort order actually applied to this page (either the explicit request sort or the store default).
    /// Serialized as the canonical enum name so storefront clients and dropdowns can match directly.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ReviewSortOrder SortBy { get; set; } = ReviewSortOrder.MostRecent;
}
