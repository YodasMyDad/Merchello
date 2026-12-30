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

    /// <summary>
    /// False when the search must not look at the e-mail address of the author, because the user may not see it.
    /// </summary>
    public bool CanSearchCustomerEmail { get; init; } = true;

    public ReviewSortOrder SortBy { get; init; } = ReviewSortOrder.MostRecent;

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = 25;
}
