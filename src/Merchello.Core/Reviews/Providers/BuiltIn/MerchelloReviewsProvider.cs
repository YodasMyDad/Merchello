using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reviews.Providers.BuiltIn;

/// <summary>
/// Built-in default Merchello reviews engine backed by local SQLite / SQL Server storage.
/// Free, zero SaaS lock-in, full photo uploads, verified buyer badges, merchant replies, and email invitations.
/// </summary>
public class MerchelloReviewsProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloNotificationPublisher notificationPublisher,
    IReviewPhotoService photoService,
    IMediaUrlResolver mediaUrlResolver,
    ILogger<MerchelloReviewsProvider> logger,
    IStoreContext? storeContext = null,
    IEmailConfigurationService? emailConfigurationService = null) : ReviewProviderBase
{
    private const string EmailsQueuedStateKey = "EmailsQueued";

    public override ReviewProviderMetadata Metadata => new()
    {
        Alias = Constants.ReviewProviders.Aliases.Merchello,
        DisplayName = "Merchello Built-In Reviews",
        Icon = "icon-rate",
        Description = "Native product & store reviews stored directly in your Merchello database with verified buyer badges, photo uploads, merchant replies, moderation, and automated post-purchase review request emails.",
        SupportsNativeReviews = true,
        SupportsProductReviews = true,
        SupportsStoreReviews = true,
        SupportsInvitations = true,
        SupportsPhotoUploads = true,
        SetupInstructions = "Active by default with zero external accounts required. Configure moderation, photo limits, and automated review invitation emails under Store Settings → Reviews."
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([]);
    }

    public override async Task<ReviewSummaryDto> GetProductSummaryAsync(
        Guid productRootId,
        string? productSku,
        string? productSlug,
        CancellationToken cancellationToken = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var reviewSettings = runtimeSettings.Reviews;

        List<(int Rating, bool IsVerified, bool HasPhotos)> rows;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rows = await scope.ExecuteWithContextAsync(async db =>
            {
                var items = await db.ProductReviews
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.ProductRootId == productRootId && r.Status == ReviewStatus.Approved)
                    .Select(r => new { r.Rating, r.IsVerifiedBuyer, r.PhotosJson })
                    .ToListAsync(cancellationToken);

                return items.Select(x => (x.Rating, x.IsVerifiedBuyer, HasPhotoJson(x.PhotosJson))).ToList();
            });
            scope.Complete();
        }

        var counts = new Dictionary<int, int>
        {
            [5] = 0,
            [4] = 0,
            [3] = 0,
            [2] = 0,
            [1] = 0
        };

        var verifiedCount = 0;
        var photoCount = 0;
        var ratingSum = 0;

        foreach (var row in rows)
        {
            var r = Math.Clamp(row.Rating, 1, 5);
            counts[r]++;
            ratingSum += r;
            if (row.IsVerified)
            {
                verifiedCount++;
            }

            if (row.HasPhotos)
            {
                photoCount++;
            }
        }

        var total = rows.Count;
        var avg = total > 0 ? Math.Round((double)ratingSum / total, 2) : 0d;

        return new ReviewSummaryDto
        {
            ProductRootId = productRootId,
            AverageRating = avg,
            TotalReviews = total,
            VerifiedReviews = verifiedCount,
            PhotoReviews = photoCount,
            RatingCounts = counts,
            ProviderAlias = Metadata.Alias,
            Enabled = reviewSettings.Enabled,
            AllowsSubmissions = reviewSettings.Enabled,
            AllowsPhotoUploads = reviewSettings.Enabled && reviewSettings.AllowPhotoUploads,
            MaxPhotosPerReview = reviewSettings.MaxPhotosPerReview,
            MaxPhotoSizeMb = reviewSettings.MaxPhotoSizeMb,
            RequireVerifiedToReview = reviewSettings.RequireVerifiedToReview,
            AllowGuestReviews = reviewSettings.AllowGuestReviews
        };
    }

    public override async Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters query,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 50);
        var effectiveSort = Enum.IsDefined(query.SortBy) ? query.SortBy : ReviewSortOrder.MostRecent;

        using var scope = efCoreScopeProvider.CreateScope();
        var (items, total) = await scope.ExecuteWithContextAsync(async db =>
        {
            var baseQuery = db.ProductReviews
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => r.ProductRootId == query.ProductRootId && r.Status == ReviewStatus.Approved);

            if (query.Rating is >= 1 and <= 5)
            {
                var rating = query.Rating.Value;
                baseQuery = baseQuery.Where(r => r.Rating == rating);
            }

            if (query.VerifiedOnly)
            {
                baseQuery = baseQuery.Where(r => r.IsVerifiedBuyer);
            }

            if (query.WithPhotosOnly)
            {
                baseQuery = baseQuery.Where(r => r.PhotosJson != null && r.PhotosJson != "" && r.PhotosJson != "[]");
            }

            var totalCount = await baseQuery.CountAsync(cancellationToken);

            var ordered = effectiveSort switch
            {
                ReviewSortOrder.HighestRated => baseQuery.OrderByDescending(r => r.Rating).ThenByDescending(r => r.DateReviewedUtc),
                ReviewSortOrder.LowestRated => baseQuery.OrderBy(r => r.Rating).ThenByDescending(r => r.DateReviewedUtc),
                ReviewSortOrder.MostHelpful => baseQuery.OrderByDescending(r => r.HelpfulYesCount).ThenByDescending(r => r.DateReviewedUtc),
                _ => baseQuery.OrderByDescending(r => r.DateReviewedUtc).ThenByDescending(r => r.DateCreatedUtc)
            };

            var entities = await ordered
                .Skip(PagingHelper.GetSkip(page, pageSize))
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            return (entities, totalCount);
        });
        scope.Complete();

        var dtos = items.Select(MapToPublicDto).ToList();
        return new ProductReviewPageDto(dtos, total, page, pageSize, effectiveSort);
    }

    public override async Task<StoreReviewCarouselDto> GetStoreReviewsAsync(
        int count,
        int minRating,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(count, 1, 24);
        var clampedMinRating = Math.Clamp(minRating, 1, 5);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var approvedQuery = db.ProductReviews
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => r.Status == ReviewStatus.Approved);

            var allRatings = await approvedQuery
                .Select(r => r.Rating)
                .ToListAsync(cancellationToken);

            var totalReviews = allRatings.Count;
            var avgRating = totalReviews > 0 ? Math.Round(allRatings.Average(), 2) : 0d;

            var featured = await approvedQuery
                .Where(r => r.Rating >= clampedMinRating)
                .OrderByDescending(r => r.IsVerifiedBuyer)
                .ThenByDescending(r => r.DateReviewedUtc)
                .Take(take)
                .Select(r => new
                {
                    Review = r,
                    ProductName = r.ProductRoot != null && r.ProductRoot.RootName != null ? r.ProductRoot.RootName : string.Empty,
                    ProductUrl = r.ProductRoot != null ? r.ProductRoot.RootUrl : null,
                    ProductImages = r.ProductRoot != null ? r.ProductRoot.RootImages : null
                })
                .ToListAsync(cancellationToken);

            var cards = featured.Select(x =>
            {
                string? imageUrl = null;
                if (x.ProductImages is { Count: > 0 })
                {
                    var first = x.ProductImages[0];
                    imageUrl = Guid.TryParse(first, out var mediaKey)
                        ? mediaUrlResolver.ResolveMediaUrl(mediaKey)
                        : first;
                }

                return new StoreReviewCarouselItemDto
                {
                    Id = x.Review.Id,
                    ProductRootId = x.Review.ProductRootId,
                    ProductName = x.ProductName,
                    ProductUrl = string.IsNullOrWhiteSpace(x.ProductUrl) ? null : "/" + x.ProductUrl.TrimStart('/'),
                    ProductImageUrl = imageUrl,
                    AuthorName = x.Review.AuthorName,
                    ReviewerLocation = x.Review.ReviewerLocation,
                    Rating = x.Review.Rating,
                    Title = x.Review.Title,
                    Body = x.Review.Body,
                    IsVerifiedBuyer = x.Review.IsVerifiedBuyer,
                    Photos = MapPhotos(x.Review.PhotosJson),
                    DateReviewedUtc = x.Review.DateReviewedUtc
                };
            }).ToList();

            return new StoreReviewCarouselDto
            {
                AverageRating = avgRating,
                TotalReviews = totalReviews,
                ProviderAlias = Metadata.Alias,
                Reviews = cards
            };
        });
        scope.Complete();

        return result;
    }

    public override async Task<ReviewInvitationDispatchResult> SendInvitationAsync(
        ReviewInvitationDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.SubmitUrl))
        {
            return ReviewInvitationDispatchResult.Failed("Review submission URL could not be generated.");
        }

        var notification = new ReviewInvitationEmailNotification(
            request.Invitation,
            request.SubmitUrl,
            request.UnsubscribeUrl ?? string.Empty,
            request.InvoiceNumber,
            request.Items,
            request.IsReminder);
        var sent = ReviewInvitationDispatchResult.Ok(request.Invitation.Id.ToString("N"));

        try
        {
            await notificationPublisher.PublishAsync(notification, cancellationToken);
            if (IsEmailQueued(notification) || emailConfigurationService == null)
            {
                return sent;
            }

            var topic = request.IsReminder ? Constants.EmailTopics.ReviewReminder : Constants.EmailTopics.ReviewRequest;
            if ((await emailConfigurationService.GetEnabledByTopicAsync(topic, cancellationToken)).Count > 0)
            {
                return ReviewInvitationDispatchResult.Failed("The e-mail could not be put in the queue. The log says why.");
            }

            logger.LogWarning(
                "No enabled e-mail for topic {Topic}, so Merchello sent nothing for review invitation {InvitationId}.",
                topic,
                request.Invitation.Id);

            // A shop may send the first e-mail with a notification handler of its own
            return request.IsReminder
                ? ReviewInvitationDispatchResult.Failed("There is no enabled e-mail for review reminders.") with { ShouldRetry = false }
                : sent;
        }
        catch (Exception ex) when (IsEmailQueued(notification))
        {
            logger.LogWarning(
                ex,
                "Review invitation {InvitationId} was queued, but another notification handler failed.",
                request.Invitation.Id);
            return sent;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to publish review invitation email notification for invitation {InvitationId}.",
                request.Invitation.Id);
            return ReviewInvitationDispatchResult.Failed(ex.Message);
        }
    }

    private static bool IsEmailQueued(ReviewInvitationEmailNotification notification) =>
        notification.State.TryGetValue(EmailsQueuedStateKey, out var count) && count is int and > 0;

    public override async Task<ReviewProviderValidationResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            int count;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                count = await scope.ExecuteWithContextAsync(async db =>
                    await db.ProductReviews
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .CountAsync(cancellationToken));
                scope.Complete();
            }

            return ReviewProviderValidationResult.Valid(new Dictionary<string, string>
            {
                ["provider"] = Metadata.DisplayName,
                ["storedReviews"] = count.ToString()
            });
        }
        catch (Exception ex)
        {
            return ReviewProviderValidationResult.Invalid($"Database check failed: {ex.Message}");
        }
    }

    private ProductReviewDto MapToPublicDto(ProductReview review) =>
        new()
        {
            Id = review.Id,
            ProductRootId = review.ProductRootId,
            ProductId = review.ProductId,
            AuthorName = review.AuthorName,
            ReviewerLocation = review.ReviewerLocation,
            VariantSummary = review.VariantSummary,
            Rating = review.Rating,
            Title = review.Title,
            Body = review.Body,
            IsVerifiedBuyer = review.IsVerifiedBuyer,
            HelpfulYesCount = review.HelpfulYesCount,
            HelpfulNoCount = review.HelpfulNoCount,
            MerchantReply = review.MerchantReply,
            MerchantReplyDateUtc = review.MerchantReplyDateUtc,
            MerchantReplyAuthorName = review.MerchantReplyAuthorName,
            Photos = MapPhotos(review.PhotosJson),
            SourceProvider = review.SourceProvider,
            DateReviewedUtc = review.DateReviewedUtc
        };

    private List<ReviewPhotoDto> MapPhotos(string? photosJson)
    {
        var descriptors = photoService.ParsePhotosJson(photosJson);
        if (descriptors.Count == 0)
        {
            return [];
        }

        List<ReviewPhotoDto> result = new(descriptors.Count);
        foreach (var d in descriptors)
        {
            var url = d.Url;
            if (string.IsNullOrWhiteSpace(url) && d.MediaKey.HasValue)
            {
                url = mediaUrlResolver.ResolveMediaUrl(d.MediaKey) ?? string.Empty;
            }
            else if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(d.StorageToken))
            {
                url = photoService.GetPublicUrl(d.StorageToken);
            }

            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            result.Add(new ReviewPhotoDto
            {
                Id = string.IsNullOrWhiteSpace(d.Id) ? (d.StorageToken ?? d.MediaKey?.ToString("N") ?? Guid.NewGuid().ToString("N")) : d.Id,
                Url = url,
                AltText = d.AltText
            });
        }

        return result;
    }

    private static bool HasPhotoJson(string? photosJson) =>
        !string.IsNullOrWhiteSpace(photosJson) &&
        !string.Equals(photosJson.Trim(), "[]", StringComparison.Ordinal);
}
