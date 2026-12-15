using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Backoffice moderation DTO for a product review.
/// </summary>
public class ReviewAdminDto
{
    public Guid Id { get; set; }

    public Guid? StoreId { get; set; }

    public Guid ProductRootId { get; set; }

    public string ProductName { get; set; } = string.Empty;

    public string? ProductUrl { get; set; }

    public Guid? ProductId { get; set; }

    public Guid? CustomerId { get; set; }

    public Guid? InvoiceId { get; set; }

    public Guid? OrderId { get; set; }

    public string AuthorName { get; set; } = string.Empty;

    public string? AuthorEmail { get; set; }

    public string? ReviewerLocation { get; set; }

    public string? VariantSummary { get; set; }

    public int Rating { get; set; }

    public string? Title { get; set; }

    public string Body { get; set; } = string.Empty;

    public ReviewStatus Status { get; set; }

    public string StatusLabel { get; set; } = string.Empty;

    public string StatusCssClass { get; set; } = string.Empty;

    public bool IsVerifiedBuyer { get; set; }

    public int HelpfulYesCount { get; set; }

    public int HelpfulNoCount { get; set; }

    public string? MerchantReply { get; set; }

    public DateTime? MerchantReplyDateUtc { get; set; }

    public string? MerchantReplyAuthorName { get; set; }

    public List<ReviewPhotoDto> Photos { get; set; } = [];

    public string SourceProvider { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public string? ExternalReviewId { get; set; }

    public DateTime DateReviewedUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime DateUpdatedUtc { get; set; }

    public bool IsAnonymized { get; set; }
}
