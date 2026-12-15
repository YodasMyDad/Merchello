namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Store-wide review KPI summary for Backoffice dashboard and storefront carousel header.
/// </summary>
public class StoreReviewSummaryDto
{
    public double AverageRating { get; set; }

    public int TotalReviews { get; set; }

    public int PendingCount { get; set; }

    public int ApprovedCount { get; set; }

    public int RejectedCount { get; set; }

    public int SpamCount { get; set; }

    public int VerifiedCount { get; set; }

    public double VerifiedPercent { get; set; }

    public int PhotoReviewsCount { get; set; }

    public string ProviderAlias { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public bool IsNativeProvider { get; set; } = true;
}
