using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Dtos;

public class ReviewQueryDto
{
    public ReviewStatus? Status { get; set; }

    public Guid? ProductRootId { get; set; }

    public int? Rating { get; set; }

    public bool? VerifiedOnly { get; set; }

    public bool? WithPhotosOnly { get; set; }

    public string? Search { get; set; }

    public ReviewSortOrder SortBy { get; set; } = ReviewSortOrder.MostRecent;

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 25;
}
