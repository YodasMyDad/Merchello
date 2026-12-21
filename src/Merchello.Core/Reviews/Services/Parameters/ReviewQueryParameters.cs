using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Services.Parameters;

public class ReviewQueryParameters
{
    public ReviewStatus? Status { get; init; }

    public Guid? ProductRootId { get; init; }

    public int? Rating { get; init; }

    public bool? VerifiedOnly { get; init; }

    public bool? WithPhotosOnly { get; init; }

    public string? Search { get; init; }

    public ReviewSortOrder SortBy { get; init; } = ReviewSortOrder.MostRecent;

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = 25;
}
