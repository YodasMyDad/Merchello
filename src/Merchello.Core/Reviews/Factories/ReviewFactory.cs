using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Reviews.Factories;

/// <summary>
/// Owns creation of ProductReview, ReviewInvitation, and ReviewVote domain entities,
/// plus cryptographic token and voter-hash helpers.
/// </summary>
public class ReviewFactory
{
    public ProductReview CreateReview(
        Guid productRootId,
        string authorName,
        int rating,
        string body,
        Guid? storeId = null,
        Guid? productId = null,
        Guid? customerId = null,
        Guid? invoiceId = null,
        Guid? orderId = null,
        string? authorEmail = null,
        string? reviewerLocation = null,
        string? variantSummary = null,
        string? title = null,
        ReviewStatus status = ReviewStatus.Pending,
        bool isVerifiedBuyer = false,
        string? photosJson = null,
        string? sourceProvider = null,
        string? externalReviewId = null,
        DateTime? dateReviewedUtc = null,
        string? merchantReply = null,
        DateTime? merchantReplyDateUtc = null,
        string? merchantReplyAuthorName = null)
    {
        var now = DateTime.UtcNow;
        var clampedRating = Math.Clamp(rating, 1, 5);
        var reviewedAt = dateReviewedUtc.HasValue
            ? DateTime.SpecifyKind(dateReviewedUtc.Value, DateTimeKind.Utc)
            : now;

        return new ProductReview
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            ProductRootId = productRootId,
            ProductId = productId,
            CustomerId = customerId,
            InvoiceId = invoiceId,
            OrderId = orderId,
            AuthorName = authorName.Trim(),
            AuthorEmail = string.IsNullOrWhiteSpace(authorEmail) ? null : authorEmail.Trim(),
            ReviewerLocation = string.IsNullOrWhiteSpace(reviewerLocation) ? null : reviewerLocation.Trim(),
            VariantSummary = string.IsNullOrWhiteSpace(variantSummary) ? null : variantSummary.Trim(),
            Rating = clampedRating,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Body = body.Trim(),
            Status = status,
            IsVerifiedBuyer = isVerifiedBuyer,
            HelpfulYesCount = 0,
            HelpfulNoCount = 0,
            MerchantReply = string.IsNullOrWhiteSpace(merchantReply) ? null : merchantReply.Trim(),
            MerchantReplyDateUtc = merchantReplyDateUtc.HasValue
                ? DateTime.SpecifyKind(merchantReplyDateUtc.Value, DateTimeKind.Utc)
                : (string.IsNullOrWhiteSpace(merchantReply) ? null : now),
            MerchantReplyAuthorName = string.IsNullOrWhiteSpace(merchantReplyAuthorName)
                ? null
                : merchantReplyAuthorName.Trim(),
            PhotosJson = string.IsNullOrWhiteSpace(photosJson) ? null : photosJson,
            SourceProvider = string.IsNullOrWhiteSpace(sourceProvider)
                ? Constants.ReviewProviders.Aliases.Merchello
                : sourceProvider.Trim(),
            ExternalReviewId = string.IsNullOrWhiteSpace(externalReviewId) ? null : externalReviewId.Trim(),
            DateReviewedUtc = reviewedAt,
            DateCreatedUtc = now,
            DateUpdatedUtc = now,
            IsAnonymized = false,
            ExtendedData = []
        };
    }

    public (ReviewInvitation Invitation, string RawToken) CreateInvitation(
        Guid invoiceId,
        string customerEmail,
        string customerName,
        DateTime scheduledForUtc,
        string providerAlias,
        Guid? storeId = null,
        Guid? orderId = null,
        Guid? customerId = null,
        string? productItemsJson = null,
        int tokenExpiryDays = 60)
    {
        var now = DateTime.UtcNow;
        var rawToken = GenerateRawToken();
        var tokenHash = ComputeTokenHash(rawToken);
        var scheduledUtc = DateTime.SpecifyKind(scheduledForUtc, DateTimeKind.Utc);
        var expiresUtc = scheduledUtc.AddDays(Math.Clamp(tokenExpiryDays, 7, 365));

        var invitation = new ReviewInvitation
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            InvoiceId = invoiceId,
            OrderId = orderId,
            CustomerId = customerId,
            CustomerEmail = customerEmail.Trim(),
            CustomerName = string.IsNullOrWhiteSpace(customerName) ? "Customer" : customerName.Trim(),
            TokenHash = tokenHash,
            TokenExpiresUtc = expiresUtc,
            ProviderAlias = string.IsNullOrWhiteSpace(providerAlias)
                ? Constants.ReviewProviders.Aliases.Merchello
                : providerAlias.Trim(),
            Status = ReviewInvitationStatus.Scheduled,
            ScheduledForUtc = scheduledUtc,
            ProductItemsJson = productItemsJson,
            DateCreatedUtc = now
        };

        return (invitation, rawToken);
    }

    public ReviewVote CreateVote(Guid reviewId, string voterHash, bool isHelpful)
    {
        return new ReviewVote
        {
            Id = GuidExtensions.NewSequentialGuid,
            ReviewId = reviewId,
            VoterHash = voterHash,
            IsHelpful = isHelpful,
            DateCreatedUtc = DateTime.UtcNow
        };
    }

    public static string GenerateRawToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static string ComputeTokenHash(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return string.Empty;
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string ComputeVoterHash(Guid reviewId, string voterIdentifier, string? salt = null)
    {
        var effectiveSalt = string.IsNullOrWhiteSpace(salt) ? "merchello-review-vote-v1" : salt;
        var payload = $"{effectiveSalt}:{reviewId:N}:{voterIdentifier.Trim().ToLowerInvariant()}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
