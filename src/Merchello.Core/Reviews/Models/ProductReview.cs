using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Customer review of a product stored by Merchello's native reviews engine or imported from a prior platform.
/// </summary>
public class ProductReview
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid? StoreId { get; set; }

    public Guid ProductRootId { get; set; }

    public ProductRoot? ProductRoot { get; set; }

    public Guid? ProductId { get; set; }

    public Guid? CustomerId { get; set; }

    public Customer? Customer { get; set; }

    public Guid? InvoiceId { get; set; }

    public Invoice? Invoice { get; set; }

    public Guid? OrderId { get; set; }

    public string AuthorName { get; set; } = string.Empty;

    public string? AuthorEmail { get; set; }

    public string? ReviewerLocation { get; set; }

    public string? VariantSummary { get; set; }

    public int Rating { get; set; }

    public string? Title { get; set; }

    public string Body { get; set; } = string.Empty;

    public ReviewStatus Status { get; set; } = ReviewStatus.Pending;

    public bool IsVerifiedBuyer { get; set; }

    public int HelpfulYesCount { get; set; }

    public int HelpfulNoCount { get; set; }

    public string? MerchantReply { get; set; }

    public DateTime? MerchantReplyDateUtc { get; set; }

    public string? MerchantReplyAuthorName { get; set; }

    public string? PhotosJson { get; set; }

    public string SourceProvider { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public string? ExternalReviewId { get; set; }

    public DateTime DateReviewedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public bool IsAnonymized { get; set; }

    public Dictionary<string, object> ExtendedData { get; set; } = [];

    public ICollection<ReviewVote> Votes { get; set; } = [];
}
