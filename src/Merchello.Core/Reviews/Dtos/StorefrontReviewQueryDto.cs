using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Dtos;

public class StorefrontReviewQueryDto
{
    public int? Rating { get; set; }

    public bool? VerifiedOnly { get; set; }

    public bool? WithPhotosOnly { get; set; }

    public ReviewSortOrder? SortBy { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 10;
}
