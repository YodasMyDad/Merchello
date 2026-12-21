using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Services.Parameters;

public class StorefrontReviewQueryParameters
{
    public Guid ProductRootId { get; init; }

    public string? ProductSku { get; init; }

    public string? ProductSlug { get; init; }

    public int? Rating { get; init; }

    public bool VerifiedOnly { get; init; }

    public bool WithPhotosOnly { get; init; }

    public ReviewSortOrder SortBy { get; init; } = ReviewSortOrder.MostRecent;

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = 10;
}
