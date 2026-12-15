namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Store-wide reviews carousel payload with overall rating summary and featured reviews.
/// </summary>
public class StoreReviewCarouselDto
{
    public double AverageRating { get; set; }

    public int TotalReviews { get; set; }

    public string ProviderAlias { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public List<StoreReviewCarouselItemDto> Reviews { get; set; } = [];
}
