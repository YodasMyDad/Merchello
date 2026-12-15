namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Aggregate rating summary and histogram for a single product.
/// </summary>
public class ReviewSummaryDto
{
    public Guid ProductRootId { get; set; }

    public double AverageRating { get; set; }

    public int TotalReviews { get; set; }

    public int VerifiedReviews { get; set; }

    public int PhotoReviews { get; set; }

    public Dictionary<int, int> RatingCounts { get; set; } = new()
    {
        [5] = 0,
        [4] = 0,
        [3] = 0,
        [2] = 0,
        [1] = 0
    };

    public string ProviderAlias { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public bool Enabled { get; set; } = true;

    public bool AllowsSubmissions { get; set; } = true;

    public bool AllowsPhotoUploads { get; set; } = true;

    public int MaxPhotosPerReview { get; set; } = 4;

    public int MaxPhotoSizeMb { get; set; } = 5;

    public bool RequireVerifiedToReview { get; set; }

    public bool AllowGuestReviews { get; set; } = true;
}
