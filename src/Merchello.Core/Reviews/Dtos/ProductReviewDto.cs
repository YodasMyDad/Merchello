namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Public storefront-safe product review DTO (never includes reviewer email or raw IP).
/// </summary>
public class ProductReviewDto
{
    public Guid Id { get; set; }

    public Guid ProductRootId { get; set; }

    public Guid? ProductId { get; set; }

    public string AuthorName { get; set; } = string.Empty;

    public string? ReviewerLocation { get; set; }

    public string? VariantSummary { get; set; }

    public int Rating { get; set; }

    public string? Title { get; set; }

    public string Body { get; set; } = string.Empty;

    public bool IsVerifiedBuyer { get; set; }

    public int HelpfulYesCount { get; set; }

    public int HelpfulNoCount { get; set; }

    public string? MerchantReply { get; set; }

    public DateTime? MerchantReplyDateUtc { get; set; }

    public string? MerchantReplyAuthorName { get; set; }

    public List<ReviewPhotoDto> Photos { get; set; } = [];

    public string SourceProvider { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public DateTime DateReviewedUtc { get; set; }
}
