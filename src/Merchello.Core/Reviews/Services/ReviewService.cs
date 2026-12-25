using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reviews.Services;

public class ReviewService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IReviewProviderManager reviewProviderManager,
    ReviewFactory reviewFactory,
    IReviewPhotoService photoService,
    IMerchelloStoreSettingsService storeSettingsService,
    ICacheService cacheService,
    IMerchelloNotificationPublisher notificationPublisher,
    IMediaUrlResolver mediaUrlResolver,
    ILogger<ReviewService> logger,
    IStoreContext? storeContext = null,
    IPaymentService? paymentService = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null) : IReviewService
{
    private static readonly TimeSpan NativeReadCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim[] InvitationSubmitLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public async Task<ReviewSummaryDto> GetProductSummaryAsync(
        Guid productRootId,
        CancellationToken cancellationToken = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var reviewSettings = runtimeSettings.Reviews;
        var active = await reviewProviderManager.GetActiveProviderAsync(cancellationToken);
        var providerAlias = active?.Metadata.Alias ?? Constants.ReviewProviders.Aliases.Merchello;

        if (!reviewSettings.Enabled)
        {
            return new ReviewSummaryDto
            {
                ProductRootId = productRootId,
                ProviderAlias = providerAlias,
                Enabled = false,
                AllowsSubmissions = false,
                AllowsPhotoUploads = false,
                MaxPhotosPerReview = reviewSettings.MaxPhotosPerReview,
                MaxPhotoSizeMb = reviewSettings.MaxPhotoSizeMb,
                RequireVerifiedToReview = reviewSettings.RequireVerifiedToReview,
                AllowGuestReviews = reviewSettings.AllowGuestReviews
            };
        }

        var storeId = ResolveCacheStoreId();
        var cacheKey = StoreCacheKeyHelper.BuildKey(storeId, "reviews", $"summary:{providerAlias}:{productRootId:N}");
        var ttl = ResolveProviderCacheTtl(active);

        return await cacheService.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                if (active == null)
                {
                    return new ReviewSummaryDto
                    {
                        ProductRootId = productRootId,
                        ProviderAlias = providerAlias,
                        Enabled = true,
                        AllowsSubmissions = false
                    };
                }

                try
                {
                    var (sku, slug) = active.Metadata.SupportsNativeReviews
                        ? (null, null)
                        : await ResolveProductLookupAsync(productRootId, ct);

                    var summary = await active.Provider.GetProductSummaryAsync(productRootId, sku, slug, ct);
                    summary.ProductRootId = productRootId;
                    summary.ProviderAlias = active.Metadata.Alias;
                    summary.Enabled = reviewSettings.Enabled;
                    summary.AllowsSubmissions = reviewSettings.Enabled && active.Metadata.SupportsNativeReviews;
                    summary.AllowsPhotoUploads = summary.AllowsSubmissions && active.Metadata.SupportsPhotoUploads && reviewSettings.AllowPhotoUploads;
                    summary.MaxPhotosPerReview = reviewSettings.MaxPhotosPerReview;
                    summary.MaxPhotoSizeMb = reviewSettings.MaxPhotoSizeMb;
                    summary.RequireVerifiedToReview = reviewSettings.RequireVerifiedToReview;
                    summary.AllowGuestReviews = reviewSettings.AllowGuestReviews;
                    return summary;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Review provider '{Alias}' failed fetching product summary for {ProductRootId}; returning empty fallback.",
                        providerAlias,
                        productRootId);

                    return new ReviewSummaryDto
                    {
                        ProductRootId = productRootId,
                        ProviderAlias = providerAlias,
                        Enabled = reviewSettings.Enabled,
                        AllowsSubmissions = reviewSettings.Enabled && active.Metadata.SupportsNativeReviews,
                        AllowsPhotoUploads = reviewSettings.Enabled && active.Metadata.SupportsNativeReviews && reviewSettings.AllowPhotoUploads,
                        MaxPhotosPerReview = reviewSettings.MaxPhotosPerReview,
                        MaxPhotoSizeMb = reviewSettings.MaxPhotoSizeMb,
                        RequireVerifiedToReview = reviewSettings.RequireVerifiedToReview,
                        AllowGuestReviews = reviewSettings.AllowGuestReviews
                    };
                }
            },
            ttl,
            [Constants.CacheTags.Reviews, StoreCacheKeyHelper.BuildTag(storeId, "reviews")],
            cancellationToken);
    }

    public async Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 50);
        var effectiveSort = Enum.IsDefined(parameters.SortBy) ? parameters.SortBy : ReviewSortOrder.MostRecent;

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        if (!runtimeSettings.Reviews.Enabled)
        {
            return new ProductReviewPageDto([], 0, page, pageSize, effectiveSort);
        }

        var active = await reviewProviderManager.GetActiveProviderAsync(cancellationToken);
        if (active == null)
        {
            return new ProductReviewPageDto([], 0, page, pageSize, effectiveSort);
        }

        var storeId = ResolveCacheStoreId();
        var cacheKey = StoreCacheKeyHelper.BuildKey(
            storeId,
            "reviews",
            $"product:{active.Metadata.Alias}:{parameters.ProductRootId:N}:r{parameters.Rating?.ToString() ?? "all"}:v{(parameters.VerifiedOnly ? 1 : 0)}:p{(parameters.WithPhotosOnly ? 1 : 0)}:s{(int)effectiveSort}:pg{page}:sz{pageSize}");
        var ttl = ResolveProviderCacheTtl(active);

        return await cacheService.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                try
                {
                    var effectiveParams = parameters;
                    var needsLookup = !active.Metadata.SupportsNativeReviews &&
                                      string.IsNullOrWhiteSpace(parameters.ProductSku) &&
                                      string.IsNullOrWhiteSpace(parameters.ProductSlug);

                    if (needsLookup || parameters.SortBy != effectiveSort)
                    {
                        var (sku, slug) = needsLookup
                            ? await ResolveProductLookupAsync(parameters.ProductRootId, ct)
                            : (parameters.ProductSku, parameters.ProductSlug);
                        effectiveParams = new StorefrontReviewQueryParameters
                        {
                            ProductRootId = parameters.ProductRootId,
                            ProductSku = sku,
                            ProductSlug = slug,
                            Rating = parameters.Rating,
                            VerifiedOnly = parameters.VerifiedOnly,
                            WithPhotosOnly = parameters.WithPhotosOnly,
                            SortBy = effectiveSort,
                            Page = page,
                            PageSize = pageSize
                        };
                    }

                    var result = await active.Provider.GetProductReviewsAsync(effectiveParams, ct);
                    result.SortBy = effectiveSort;
                    return result;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Review provider '{Alias}' failed fetching product reviews for {ProductRootId}; returning empty page.",
                        active.Metadata.Alias,
                        parameters.ProductRootId);
                    return new ProductReviewPageDto([], 0, page, pageSize, effectiveSort);
                }
            },
            ttl,
            [Constants.CacheTags.Reviews, StoreCacheKeyHelper.BuildTag(storeId, "reviews")],
            cancellationToken);
    }

    public async Task<StoreReviewCarouselDto> GetStoreReviewsCarouselAsync(
        int count = 6,
        int minRating = 4,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(count, 1, 24);
        var clampedMin = Math.Clamp(minRating, 1, 5);
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var active = await reviewProviderManager.GetActiveProviderAsync(cancellationToken);
        var providerAlias = active?.Metadata.Alias ?? Constants.ReviewProviders.Aliases.Merchello;

        if (!runtimeSettings.Reviews.Enabled || active == null)
        {
            return new StoreReviewCarouselDto { ProviderAlias = providerAlias };
        }

        var storeId = ResolveCacheStoreId();
        var cacheKey = StoreCacheKeyHelper.BuildKey(storeId, "reviews", $"carousel:{providerAlias}:c{take}:m{clampedMin}");
        var ttl = ResolveProviderCacheTtl(active);

        return await cacheService.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                try
                {
                    return await active.Provider.GetStoreReviewsAsync(take, clampedMin, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Review provider '{Alias}' failed fetching store reviews carousel; returning empty fallback.",
                        providerAlias);
                    return new StoreReviewCarouselDto { ProviderAlias = providerAlias };
                }
            },
            ttl,
            [Constants.CacheTags.Reviews, StoreCacheKeyHelper.BuildTag(storeId, "reviews")],
            cancellationToken);
    }

    public async Task<CrudResult<ProductReviewDto>> SubmitReviewAsync(
        SubmitReviewParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductReviewDto>();

        if (!string.IsNullOrWhiteSpace(parameters.WebsiteHoneypot))
        {
            result.AddErrorMessage("Review submission rejected.");
            return result;
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var settings = runtimeSettings.Reviews;
        if (!settings.Enabled)
        {
            result.AddErrorMessage("Product reviews are currently disabled for this store.");
            return result;
        }

        var active = await reviewProviderManager.GetActiveProviderAsync(cancellationToken);
        if (active != null && !active.Metadata.SupportsNativeReviews)
        {
            result.AddErrorMessage($"Direct storefront submissions are managed externally by {active.Metadata.DisplayName}.");
            return result;
        }

        if (parameters.ProductRootId == Guid.Empty)
        {
            result.AddErrorMessage("A valid product is required.");
            return result;
        }

        if (parameters.Rating is < 1 or > 5)
        {
            result.AddErrorMessage("Rating must be between 1 and 5 stars.");
            return result;
        }

        var authorName = ReviewPhotoService.SanitizePlainText(parameters.AuthorName, 200);
        if (string.IsNullOrWhiteSpace(authorName))
        {
            result.AddErrorMessage("Your name is required.");
            return result;
        }

        var body = ReviewPhotoService.SanitizePlainText(parameters.Body, 5000);
        if (body.Length < 2)
        {
            result.AddErrorMessage("Please enter your review text.");
            return result;
        }

        var title = ReviewPhotoService.SanitizePlainText(parameters.Title, 200);
        var location = ReviewPhotoService.SanitizePlainText(parameters.ReviewerLocation, 150);
        var variantSummary = ReviewPhotoService.SanitizePlainText(parameters.VariantSummary, 300);
        var rawEmail = !string.IsNullOrWhiteSpace(parameters.AuthenticatedCustomerEmail)
            ? parameters.AuthenticatedCustomerEmail.Trim()
            : parameters.AuthorEmail?.Trim();

        var hasInvitationToken = !string.IsNullOrWhiteSpace(parameters.InvitationToken);

        if (!settings.AllowGuestReviews && !parameters.AuthenticatedCustomerId.HasValue && !hasInvitationToken)
        {
            result.AddErrorMessage("Please sign in to submit a product review.");
            return result;
        }

        // Validate photos
        List<ReviewPhotoDescriptor> photos = [];
        if (parameters.PhotoTokens is { Count: > 0 })
        {
            if (!settings.AllowPhotoUploads)
            {
                result.AddErrorMessage("Photo uploads are currently disabled.");
                return result;
            }

            var distinctTokens = parameters.PhotoTokens
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctTokens.Count > settings.MaxPhotosPerReview)
            {
                result.AddErrorMessage($"You can attach up to {settings.MaxPhotosPerReview} photo(s) per review.");
                return result;
            }

            foreach (var token in distinctTokens)
            {
                if (!photoService.IsValidToken(token) || !photoService.PhotoExists(token))
                {
                    result.AddErrorMessage("One or more uploaded photos are invalid or expired.");
                    return result;
                }

                photos.Add(new ReviewPhotoDescriptor
                {
                    Id = token,
                    StorageToken = token,
                    Url = photoService.GetPublicUrl(token)
                });
            }
        }

        // An account whose address is not confirmed must not learn here what somebody else bought with it
        List<Guid> hiddenInvoiceIds = !hasInvitationToken && orderVisibilityService != null && parameters.AuthenticatedCustomerId is { } accountCustomerId
            ? [.. await orderVisibilityService.GetHiddenInvoiceIdsAsync(accountCustomerId, cancellationToken)]
            : [];

        ProductReview? createdReview = null;
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var invitationTokenHash = hasInvitationToken
            ? ReviewFactory.ComputeTokenHash(parameters.InvitationToken!)
            : null;
        SemaphoreSlim? invitationLock = null;
        if (invitationTokenHash != null)
        {
            var lockIndex = (int)((uint)StringComparer.Ordinal.GetHashCode(invitationTokenHash) % (uint)InvitationSubmitLocks.Length);
            invitationLock = InvitationSubmitLocks[lockIndex];
            await invitationLock.WaitAsync(cancellationToken);
        }

        try
        {
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var errorMessage = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var nowUtc = DateTime.UtcNow;
                var productRoot = await db.RootProducts
                    .AsNoTracking()
                    .Where(p => p.Id == parameters.ProductRootId)
                    .Select(p => new { p.Id, p.Status, p.PublishAtUtc, p.UnpublishAtUtc })
                    .FirstOrDefaultAsync(cancellationToken);
                if (productRoot == null ||
                    productRoot.Status != ProductStatus.Active ||
                    (productRoot.PublishAtUtc.HasValue && productRoot.PublishAtUtc.Value > nowUtc) ||
                    (productRoot.UnpublishAtUtc.HasValue && productRoot.UnpublishAtUtc.Value <= nowUtc))
                {
                    return "Product not found.";
                }

                if (storeContext is { IsAllStoresScope: false } && storeContext.CurrentStoreId != Guid.Empty)
                {
                    var activeStoreId = storeContext.CurrentStoreId;
                    var restrictCatalog = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.Id == activeStoreId)
                        .Select(s => s.RestrictCatalogToAssignedProducts)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (restrictCatalog)
                    {
                        var isAssignedToStore = await db.MerchelloStoreProducts
                            .AsNoTracking()
                            .AnyAsync(
                                sp => sp.StoreId == activeStoreId && sp.ProductRootId == parameters.ProductRootId,
                                cancellationToken);
                        if (!isAssignedToStore)
                        {
                            return "Product not found.";
                        }
                    }
                }

                if (photos.Count > 0)
                {
                    foreach (var photo in photos)
                    {
                        var token = photo.StorageToken;
                        if (string.IsNullOrWhiteSpace(token))
                        {
                            continue;
                        }

                        if (await IsPhotoTokenReferencedAsync(db, token, cancellationToken))
                        {
                            return "One or more uploaded photos are invalid or have already been used.";
                        }
                    }
                }

                var isVerifiedBuyer = false;
                Guid? matchedCustomerId = parameters.AuthenticatedCustomerId;
                Guid? matchedInvoiceId = null;
                Guid? matchedOrderId = null;
                Guid? matchedProductId = parameters.ProductId;
                var effectiveEmail = rawEmail;

                // 1. Check signed invitation token
                if (hasInvitationToken && invitationTokenHash != null)
                {
                    var invitation = await FindInvitationForUpdateAsync(db, invitationTokenHash, cancellationToken);

                    if (invitation == null)
                    {
                        return "Invalid review invitation link.";
                    }

                    if (invitation.TokenExpiresUtc <= nowUtc)
                    {
                        return "This review invitation link has expired.";
                    }

                    if (invitation.Status == ReviewInvitationStatus.Completed)
                    {
                        return "This review invitation has already been completed.";
                    }

                    if (invitation.Status is ReviewInvitationStatus.OptedOut or ReviewInvitationStatus.Cancelled)
                    {
                        return "This review invitation is no longer active.";
                    }

                    var items = ParseInvitationItems(invitation.ProductItemsJson);
                    var matchingItem = items.FirstOrDefault(i => i.ProductRootId == parameters.ProductRootId);
                    if (items.Count > 0 && matchingItem == null)
                    {
                        return "This product was not part of the invited order.";
                    }

                    if (matchingItem?.IsReviewed == true)
                    {
                        return "You have already submitted a review for this item.";
                    }

                    var alreadyReviewedForInvoice = await db.ProductReviews
                        .AsNoTracking()
                        .AnyAsync(
                            r => r.InvoiceId == invitation.InvoiceId && r.ProductRootId == parameters.ProductRootId,
                            cancellationToken);
                    if (alreadyReviewedForInvoice)
                    {
                        return "You have already submitted a review for this item.";
                    }

                    isVerifiedBuyer = true;
                    matchedInvoiceId = invitation.InvoiceId;
                    matchedOrderId = invitation.OrderId;
                    matchedCustomerId = invitation.CustomerId ?? matchedCustomerId;
                    effectiveEmail = string.IsNullOrWhiteSpace(effectiveEmail) ? invitation.CustomerEmail : effectiveEmail;

                    if (matchingItem != null)
                    {
                        matchedProductId ??= matchingItem.ProductId;
                        if (string.IsNullOrWhiteSpace(variantSummary) && !string.IsNullOrWhiteSpace(matchingItem.VariantSummary))
                        {
                            variantSummary = matchingItem.VariantSummary;
                        }

                        matchingItem.IsReviewed = true;
                        invitation.ProductItemsJson = JsonSerializer.Serialize(items, JsonOptions);
                        if (items.All(i => i.IsReviewed))
                        {
                            invitation.Status = ReviewInvitationStatus.Completed;
                            invitation.CompletedAtUtc = nowUtc;
                        }
                    }
                    else
                    {
                        // Legacy/empty-items invitation: complete on first use to prevent token replay
                        invitation.Status = ReviewInvitationStatus.Completed;
                        invitation.CompletedAtUtc = nowUtc;
                    }

                    if (!targetStoreId.HasValue && invitation.StoreId.HasValue)
                    {
                        targetStoreId = invitation.StoreId;
                    }
                }
                else if (matchedCustomerId.HasValue)
                {
                    // 2. Match verified purchase strictly against the authenticated member's CustomerId
                    // (never trust an unauthenticated AuthorEmail for verified-buyer status or customer attribution)
                    // and require a paid/settled or confirmed Purchase Order invoice (never abandoned unpaid checkouts
                    // or fully refunded / charged-back orders).
                    var authenticatedCustomerId = matchedCustomerId.Value;

                    var alreadyReviewed = await db.ProductReviews
                        .AsNoTracking()
                        .AnyAsync(
                            r => r.StoreId == targetStoreId &&
                                 r.ProductRootId == parameters.ProductRootId &&
                                 r.CustomerId == authenticatedCustomerId,
                            cancellationToken);
                    if (alreadyReviewed)
                    {
                        return "You have already submitted a review for this product.";
                    }

                    var variantIds = await db.Products
                        .AsNoTracking()
                        .Where(p => p.ProductRootId == parameters.ProductRootId)
                        .Select(p => p.Id)
                        .ToListAsync(cancellationToken);

                    if (variantIds.Count > 0)
                    {
                        var candidateInvoices = await db.Invoices
                            .AsNoTracking()
                            .Include(i => i.Payments)
                            .ApplyStoreScope(storeContext, i => i.StoreId)
                            .Where(i => !i.IsDeleted &&
                                        !i.IsCancelled &&
                                        i.CustomerId == authenticatedCustomerId &&
                                        !hiddenInvoiceIds.Contains(i.Id) &&
                                        (!string.IsNullOrWhiteSpace(i.PurchaseOrder) ||
                                         i.Payments!.Any(p => p.PaymentSuccess &&
                                                              p.PaymentType == PaymentType.Payment &&
                                                              p.CaptureStatus == PaymentCaptureStatus.Captured)))
                            .OrderByDescending(i => i.DateCreated)
                            .Take(25)
                            .ToListAsync(cancellationToken);

                        var qualifiedInvoiceIds = candidateInvoices
                            .Where(IsInvoiceQualifiedForVerifiedReview)
                            .Select(i => i.Id)
                            .ToList();

                        if (qualifiedInvoiceIds.Count > 0)
                        {
                            var matchedLine = await db.Orders
                                .AsNoTracking()
                                .Where(o => qualifiedInvoiceIds.Contains(o.InvoiceId))
                                .SelectMany(o => o.LineItems!, (o, li) => new
                                {
                                    o.InvoiceId,
                                    OrderId = o.Id,
                                    li.ProductId
                                })
                                .FirstOrDefaultAsync(
                                    x => x.ProductId.HasValue && variantIds.Contains(x.ProductId.Value),
                                    cancellationToken);

                            if (matchedLine != null)
                            {
                                isVerifiedBuyer = true;
                                matchedInvoiceId = matchedLine.InvoiceId;
                                matchedOrderId = matchedLine.OrderId;
                                matchedProductId ??= matchedLine.ProductId;
                            }
                        }
                    }
                }

                if (matchedCustomerId.HasValue && hasInvitationToken)
                {
                    var alreadyReviewedByCustomer = await db.ProductReviews
                        .AsNoTracking()
                        .AnyAsync(
                            r => r.StoreId == targetStoreId &&
                                 r.ProductRootId == parameters.ProductRootId &&
                                 r.CustomerId == matchedCustomerId.Value,
                            cancellationToken);
                    if (alreadyReviewedByCustomer)
                    {
                        return "You have already submitted a review for this product.";
                    }
                }

                if (settings.RequireVerifiedToReview && !isVerifiedBuyer)
                {
                    return "Only verified buyers who have purchased this product can submit a review.";
                }

                var initialStatus = isVerifiedBuyer
                    ? (settings.AutoApproveVerified ? ReviewStatus.Approved : ReviewStatus.Pending)
                    : (settings.AutoApproveUnverified ? ReviewStatus.Approved : ReviewStatus.Pending);

                createdReview = reviewFactory.CreateReview(
                    productRootId: parameters.ProductRootId,
                    authorName: authorName,
                    rating: parameters.Rating,
                    body: body,
                    storeId: targetStoreId,
                    productId: matchedProductId,
                    customerId: matchedCustomerId,
                    invoiceId: matchedInvoiceId,
                    orderId: matchedOrderId,
                    authorEmail: effectiveEmail,
                    reviewerLocation: location,
                    variantSummary: variantSummary,
                    title: title,
                    status: initialStatus,
                    isVerifiedBuyer: isVerifiedBuyer,
                    photosJson: photoService.SerializePhotos(photos),
                    sourceProvider: Constants.ReviewProviders.Aliases.Merchello);

                db.ProductReviews.Add(createdReview);
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException ex) when (IsCustomerReviewUniqueConstraintViolation(ex))
                {
                    createdReview = null;
                    return "You have already submitted a review for this product.";
                }

                return (string?)null;
            });

            if (errorMessage != null)
            {
                result.AddErrorMessage(errorMessage);
                return result;
            }

            scope.Complete();
        }
        }
        finally
        {
            invitationLock?.Release();
        }

        if (createdReview == null)
        {
            result.AddErrorMessage("Unable to save product review.");
            return result;
        }

        await InvalidateReviewsCacheAsync(CancellationToken.None);
        await PublishReviewNotificationSafelyAsync(new ReviewCreatedNotification(createdReview));

        if (createdReview.Status == ReviewStatus.Approved)
        {
            await PublishReviewNotificationSafelyAsync(new ReviewApprovedNotification(createdReview));
        }

        result.ResultObject = MapToPublicDto(createdReview);
        return result;
    }

    public async Task<CrudResult<ReviewVoteResultDto>> VoteHelpfulAsync(
        VoteReviewParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ReviewVoteResultDto>();
        if (parameters.ReviewId == Guid.Empty || string.IsNullOrWhiteSpace(parameters.VoterIdentifier))
        {
            result.AddErrorMessage("Invalid vote request.");
            return result;
        }

        var voterHash = ReviewFactory.ComputeVoterHash(parameters.ReviewId, parameters.VoterIdentifier);
        ReviewVoteResultDto? voteDto = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var error = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var review = await db.ProductReviews
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == parameters.ReviewId && r.Status == ReviewStatus.Approved, cancellationToken);

                if (review == null)
                {
                    return "Review not found.";
                }

                var existingVote = await db.ReviewVotes
                    .FirstOrDefaultAsync(v => v.ReviewId == review.Id && v.VoterHash == voterHash, cancellationToken);

                if (existingVote == null)
                {
                    var vote = reviewFactory.CreateVote(review.Id, voterHash, parameters.IsHelpful);
                    db.ReviewVotes.Add(vote);

                    if (parameters.IsHelpful)
                    {
                        review.HelpfulYesCount++;
                    }
                    else
                    {
                        review.HelpfulNoCount++;
                    }
                }
                else if (existingVote.IsHelpful != parameters.IsHelpful)
                {
                    existingVote.IsHelpful = parameters.IsHelpful;
                    if (parameters.IsHelpful)
                    {
                        review.HelpfulYesCount++;
                        review.HelpfulNoCount = Math.Max(0, review.HelpfulNoCount - 1);
                    }
                    else
                    {
                        review.HelpfulNoCount++;
                        review.HelpfulYesCount = Math.Max(0, review.HelpfulYesCount - 1);
                    }
                }

                review.DateUpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);

                voteDto = new ReviewVoteResultDto
                {
                    ReviewId = review.Id,
                    HelpfulYesCount = review.HelpfulYesCount,
                    HelpfulNoCount = review.HelpfulNoCount,
                    UserVoteIsHelpful = parameters.IsHelpful
                };

                return (string?)null;
            });

            if (error != null)
            {
                result.AddErrorMessage(error);
                return result;
            }

            scope.Complete();
        }

        await InvalidateReviewsCacheAsync(CancellationToken.None);
        result.ResultObject = voteDto;
        return result;
    }

    public async Task<ReviewInvitationPageDto?> GetInvitationByTokenAsync(
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return null;
        }

        var tokenHash = ReviewFactory.ComputeTokenHash(rawToken);
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var invitation = await db.ReviewInvitations
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.TokenHash == tokenHash || i.ReminderTokenHash == tokenHash, cancellationToken);

            if (invitation == null)
            {
                return null;
            }

            var invoice = await db.Invoices
                .AsNoTracking()
                .Where(i => i.Id == invitation.InvoiceId)
                .Select(i => new { i.InvoiceNumber, i.DateCreated })
                .FirstOrDefaultAsync(cancellationToken);

            var items = ParseInvitationItems(invitation.ProductItemsJson);

            return new ReviewInvitationPageDto
            {
                InvitationId = invitation.Id,
                StoreName = !string.IsNullOrWhiteSpace(runtimeSettings.Merchello.Store?.Name)
                    ? runtimeSettings.Merchello.Store.Name
                    : "Store",
                CustomerName = invitation.CustomerName,
                InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                OrderDateUtc = invoice?.DateCreated ?? invitation.DateCreatedUtc,
                IsExpired = invitation.TokenExpiresUtc <= DateTime.UtcNow,
                IsCompleted = invitation.Status == ReviewInvitationStatus.Completed || (items.Count > 0 && items.All(i => i.IsReviewed)),
                IsOptedOut = invitation.Status is ReviewInvitationStatus.OptedOut or ReviewInvitationStatus.Cancelled,
                AllowPhotoUploads = runtimeSettings.Reviews.AllowPhotoUploads,
                MaxPhotosPerReview = runtimeSettings.Reviews.MaxPhotosPerReview,
                MaxPhotoSizeMb = runtimeSettings.Reviews.MaxPhotoSizeMb,
                Items = items
            };
        });
        scope.Complete();

        return data;
    }

    public async Task<bool> OptOutInvitationAsync(
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return false;
        }

        var tokenHash = ReviewFactory.ComputeTokenHash(rawToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var invitation = await FindInvitationForUpdateAsync(db, tokenHash, cancellationToken);

            if (invitation == null)
            {
                return false;
            }

            invitation.Status = ReviewInvitationStatus.OptedOut;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();

        return updated;
    }

    /// <summary>
    /// Finds an invitation by the link of its first e-mail or of its reminder. The two links lead to one row,
    /// so the row is locked before it is read.
    /// </summary>
    private static async Task<ReviewInvitation?> FindInvitationForUpdateAsync(
        MerchelloDbContext db,
        string tokenHash,
        CancellationToken ct)
    {
        var id = await db.ReviewInvitations
            .AsNoTracking()
            .Where(i => i.TokenHash == tokenHash || i.ReminderTokenHash == tokenHash)
            .Select(i => (Guid?)i.Id)
            .FirstOrDefaultAsync(ct);
        if (id == null)
        {
            return null;
        }

        await SqlServerRowLock.AcquireAsync<ReviewInvitation>(db, id.Value, ct);
        return await db.ReviewInvitations.FirstOrDefaultAsync(i => i.Id == id, ct);
    }

    public async Task<ReviewAdminPageDto> QueryReviewsAsync(
        ReviewQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 100);

        using var scope = efCoreScopeProvider.CreateScope();
        var (rows, total) = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.ProductReviews
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId);

            if (parameters.Status.HasValue)
            {
                var status = parameters.Status.Value;
                query = query.Where(r => r.Status == status);
            }

            if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
            {
                var prId = parameters.ProductRootId.Value;
                query = query.Where(r => r.ProductRootId == prId);
            }

            if (parameters.Rating is >= 1 and <= 5)
            {
                var rating = parameters.Rating.Value;
                query = query.Where(r => r.Rating == rating);
            }

            if (parameters.VerifiedOnly == true)
            {
                query = query.Where(r => r.IsVerifiedBuyer);
            }

            if (parameters.WithPhotosOnly == true)
            {
                query = query.Where(r => r.PhotosJson != null && r.PhotosJson != "" && r.PhotosJson != "[]");
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLower();
                query = query.Where(r =>
                    r.AuthorName.ToLower().Contains(term) ||
                    (r.AuthorEmail != null && r.AuthorEmail.ToLower().Contains(term)) ||
                    (r.Title != null && r.Title.ToLower().Contains(term)) ||
                    r.Body.ToLower().Contains(term) ||
                    (r.ProductRoot != null && r.ProductRoot.RootName != null && r.ProductRoot.RootName.ToLower().Contains(term)));
            }

            var totalCount = await query.CountAsync(cancellationToken);

            var ordered = parameters.SortBy switch
            {
                ReviewSortOrder.HighestRated => query.OrderByDescending(r => r.Rating).ThenByDescending(r => r.DateReviewedUtc),
                ReviewSortOrder.LowestRated => query.OrderBy(r => r.Rating).ThenByDescending(r => r.DateReviewedUtc),
                ReviewSortOrder.MostHelpful => query.OrderByDescending(r => r.HelpfulYesCount).ThenByDescending(r => r.DateReviewedUtc),
                _ => query.OrderByDescending(r => r.DateReviewedUtc).ThenByDescending(r => r.DateCreatedUtc)
            };

            var items = await ordered
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(r => new
                {
                    Review = r,
                    ProductName = r.ProductRoot != null && r.ProductRoot.RootName != null ? r.ProductRoot.RootName : string.Empty,
                    ProductUrl = r.ProductRoot != null ? r.ProductRoot.RootUrl : null
                })
                .ToListAsync(cancellationToken);

            return (items, totalCount);
        });
        scope.Complete();

        var dtos = rows.Select(x => MapToAdminDto(x.Review, x.ProductName ?? string.Empty, x.ProductUrl)).ToList();
        return new ReviewAdminPageDto(dtos, total, page, pageSize);
    }

    public async Task<ReviewAdminDto?> GetReviewByIdAsync(
        Guid reviewId,
        CancellationToken cancellationToken = default)
    {
        if (reviewId == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var item = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductReviews
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => r.Id == reviewId)
                .Select(r => new
                {
                    Review = r,
                    ProductName = r.ProductRoot != null && r.ProductRoot.RootName != null ? r.ProductRoot.RootName : string.Empty,
                    ProductUrl = r.ProductRoot != null ? r.ProductRoot.RootUrl : null
                })
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();

        return item == null ? null : MapToAdminDto(item.Review, item.ProductName ?? string.Empty, item.ProductUrl);
    }

    public async Task<StoreReviewSummaryDto> GetStoreSummaryAsync(
        CancellationToken cancellationToken = default)
    {
        var active = await reviewProviderManager.GetActiveProviderAsync(cancellationToken);
        var providerAlias = active?.Metadata.Alias ?? Constants.ReviewProviders.Aliases.Merchello;
        var isNative = active?.Metadata.SupportsNativeReviews ?? true;

        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductReviews
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Select(r => new { r.Status, r.Rating, r.IsVerifiedBuyer, r.PhotosJson })
                .ToListAsync(cancellationToken));
        scope.Complete();

        var total = rows.Count;
        var pending = 0;
        var approved = 0;
        var rejected = 0;
        var spam = 0;
        var verified = 0;
        var withPhotos = 0;
        var approvedRatingSum = 0;

        foreach (var row in rows)
        {
            switch (row.Status)
            {
                case ReviewStatus.Pending:
                    pending++;
                    break;
                case ReviewStatus.Approved:
                    approved++;
                    approvedRatingSum += Math.Clamp(row.Rating, 1, 5);
                    break;
                case ReviewStatus.Rejected:
                    rejected++;
                    break;
                case ReviewStatus.Spam:
                    spam++;
                    break;
            }

            if (row.IsVerifiedBuyer)
            {
                verified++;
            }

            if (!string.IsNullOrWhiteSpace(row.PhotosJson) &&
                !string.Equals(row.PhotosJson.Trim(), "[]", StringComparison.Ordinal))
            {
                withPhotos++;
            }
        }

        return new StoreReviewSummaryDto
        {
            AverageRating = approved > 0 ? Math.Round((double)approvedRatingSum / approved, 2) : 0d,
            TotalReviews = total,
            PendingCount = pending,
            ApprovedCount = approved,
            RejectedCount = rejected,
            SpamCount = spam,
            VerifiedCount = verified,
            VerifiedPercent = total > 0 ? Math.Round((double)verified * 100d / total, 1) : 0d,
            PhotoReviewsCount = withPhotos,
            ProviderAlias = providerAlias,
            IsNativeProvider = isNative
        };
    }

    public async Task<CrudResult<ReviewAdminDto>> ModerateReviewAsync(
        ModerateReviewParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ReviewAdminDto>();
        ProductReview? updatedEntity = null;
        var previousStatus = ReviewStatus.Pending;
        var statusChanged = false;
        var transitionedToApproved = false;
        string productName = string.Empty;
        string? productUrl = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var found = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var review = await db.ProductReviews
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Include(r => r.ProductRoot)
                    .FirstOrDefaultAsync(r => r.Id == parameters.ReviewId, cancellationToken);

                if (review == null)
                {
                    return false;
                }

                previousStatus = review.Status;
                statusChanged = previousStatus != parameters.Status;
                transitionedToApproved = previousStatus != ReviewStatus.Approved && parameters.Status == ReviewStatus.Approved;
                review.Status = parameters.Status;
                review.DateUpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);

                updatedEntity = review;
                productName = review.ProductRoot?.RootName ?? string.Empty;
                productUrl = review.ProductRoot?.RootUrl;
                return true;
            });

            if (!found)
            {
                result.AddErrorMessage("Review not found.");
                return result;
            }

            scope.Complete();
        }

        await InvalidateReviewsCacheAsync(CancellationToken.None);

        if (updatedEntity != null)
        {
            if (transitionedToApproved)
            {
                await PublishReviewNotificationSafelyAsync(new ReviewApprovedNotification(updatedEntity));
            }

            if (statusChanged)
            {
                await PublishReviewNotificationSafelyAsync(
                    new ReviewStatusChangedNotification(updatedEntity, previousStatus, updatedEntity.Status));
            }
        }

        result.ResultObject = MapToAdminDto(updatedEntity!, productName, productUrl);
        return result;
    }

    public async Task<CrudResult<int>> BulkModerateReviewsAsync(
        IReadOnlyCollection<Guid> reviewIds,
        ReviewStatus status,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<int>();
        if (reviewIds == null || reviewIds.Count == 0)
        {
            result.ResultObject = 0;
            return result;
        }

        var ids = reviewIds.Distinct().ToList();
        List<ProductReview> newlyApproved = [];
        List<(ProductReview Review, ReviewStatus OldStatus)> statusTransitions = [];
        int updatedCount;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updatedCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var reviews = await db.ProductReviews
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => ids.Contains(r.Id))
                    .ToListAsync(cancellationToken);

                var now = DateTime.UtcNow;
                foreach (var review in reviews)
                {
                    var oldStatus = review.Status;
                    if (oldStatus != ReviewStatus.Approved && status == ReviewStatus.Approved)
                    {
                        newlyApproved.Add(review);
                    }

                    if (oldStatus != status)
                    {
                        statusTransitions.Add((review, oldStatus));
                    }

                    review.Status = status;
                    review.DateUpdatedUtc = now;
                }

                await db.SaveChangesAsync(cancellationToken);
                return reviews.Count;
            });
            scope.Complete();
        }

        await InvalidateReviewsCacheAsync(CancellationToken.None);

        foreach (var approved in newlyApproved)
        {
            await PublishReviewNotificationSafelyAsync(new ReviewApprovedNotification(approved));
        }

        foreach (var (review, oldStatus) in statusTransitions)
        {
            await PublishReviewNotificationSafelyAsync(new ReviewStatusChangedNotification(review, oldStatus, status));
        }

        result.ResultObject = updatedCount;
        return result;
    }

    public async Task<CrudResult<ReviewAdminDto>> SaveMerchantReplyAsync(
        SaveMerchantReplyParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ReviewAdminDto>();
        ProductReview? updatedEntity = null;
        string productName = string.Empty;
        string? productUrl = null;
        var hasReply = false;

        var cleanReply = ReviewPhotoService.SanitizePlainText(parameters.Reply, 4000);
        var cleanAuthor = ReviewPhotoService.SanitizePlainText(parameters.AuthorName, 200);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var found = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var review = await db.ProductReviews
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Include(r => r.ProductRoot)
                    .FirstOrDefaultAsync(r => r.Id == parameters.ReviewId, cancellationToken);

                if (review == null)
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(cleanReply))
                {
                    review.MerchantReply = null;
                    review.MerchantReplyDateUtc = null;
                    review.MerchantReplyAuthorName = null;
                }
                else
                {
                    review.MerchantReply = cleanReply;
                    review.MerchantReplyDateUtc = DateTime.UtcNow;
                    review.MerchantReplyAuthorName = string.IsNullOrWhiteSpace(cleanAuthor) ? null : cleanAuthor;
                    hasReply = true;
                }

                review.DateUpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);

                updatedEntity = review;
                productName = review.ProductRoot?.RootName ?? string.Empty;
                productUrl = review.ProductRoot?.RootUrl;
                return true;
            });

            if (!found)
            {
                result.AddErrorMessage("Review not found.");
                return result;
            }

            scope.Complete();
        }

        await InvalidateReviewsCacheAsync(CancellationToken.None);

        if (hasReply && updatedEntity != null)
        {
            await PublishReviewNotificationSafelyAsync(new ReviewRepliedNotification(updatedEntity));
        }

        result.ResultObject = MapToAdminDto(updatedEntity!, productName, productUrl);
        return result;
    }

    public async Task<CrudResult<bool>> DeleteReviewAsync(
        Guid reviewId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        List<string> photoTokensToDelete = [];
        (Guid ReviewId, Guid ProductRootId, ReviewStatus PreviousStatus, Guid? StoreId)? deletedSnapshot = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var review = await db.ProductReviews
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == reviewId, cancellationToken);

                if (review == null)
                {
                    return false;
                }

                deletedSnapshot = (review.Id, review.ProductRootId, review.Status, review.StoreId);
                List<string> candidateTokens = [];
                CollectLocalPhotoTokens(review.PhotosJson, candidateTokens);
                db.ProductReviews.Remove(review);
                await db.SaveChangesAsync(cancellationToken);

                foreach (var token in candidateTokens.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!await IsPhotoTokenReferencedAsync(db, token, cancellationToken))
                    {
                        photoTokensToDelete.Add(token);
                    }
                }

                return true;
            });

            if (!deleted)
            {
                result.AddErrorMessage("Review not found.");
                return result;
            }

            scope.Complete();
        }

        foreach (var token in photoTokensToDelete)
        {
            photoService.DeletePhoto(token);
        }

        await InvalidateReviewsCacheAsync(CancellationToken.None);

        if (deletedSnapshot.HasValue)
        {
            await PublishReviewNotificationSafelyAsync(new ReviewDeletedNotification(
                deletedSnapshot.Value.ReviewId,
                deletedSnapshot.Value.ProductRootId,
                deletedSnapshot.Value.PreviousStatus,
                deletedSnapshot.Value.StoreId));
        }

        result.ResultObject = true;
        return result;
    }

    public async Task<CrudResult<int>> BulkDeleteReviewsAsync(
        IReadOnlyCollection<Guid> reviewIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<int>();
        if (reviewIds == null || reviewIds.Count == 0)
        {
            result.ResultObject = 0;
            return result;
        }

        var ids = reviewIds.Distinct().ToList();
        List<string> photoTokensToDelete = [];
        List<(Guid ReviewId, Guid ProductRootId, ReviewStatus PreviousStatus, Guid? StoreId)> deletedSnapshots = [];
        int deletedCount;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deletedCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var reviews = await db.ProductReviews
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => ids.Contains(r.Id))
                    .ToListAsync(cancellationToken);

                List<string> candidateTokens = [];
                foreach (var review in reviews)
                {
                    deletedSnapshots.Add((review.Id, review.ProductRootId, review.Status, review.StoreId));
                    CollectLocalPhotoTokens(review.PhotosJson, candidateTokens);
                }

                db.ProductReviews.RemoveRange(reviews);
                await db.SaveChangesAsync(cancellationToken);

                foreach (var token in candidateTokens.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!await IsPhotoTokenReferencedAsync(db, token, cancellationToken))
                    {
                        photoTokensToDelete.Add(token);
                    }
                }

                return reviews.Count;
            });
            scope.Complete();
        }

        foreach (var token in photoTokensToDelete)
        {
            photoService.DeletePhoto(token);
        }

        await InvalidateReviewsCacheAsync(CancellationToken.None);

        foreach (var deleted in deletedSnapshots)
        {
            await PublishReviewNotificationSafelyAsync(new ReviewDeletedNotification(
                deleted.ReviewId,
                deleted.ProductRootId,
                deleted.PreviousStatus,
                deleted.StoreId));
        }

        result.ResultObject = deletedCount;
        return result;
    }

    public async Task InvalidateReviewsCacheAsync(CancellationToken cancellationToken = default)
    {
        await cacheService.RemoveByTagAsync(Constants.CacheTags.Reviews, cancellationToken);
    }

    public async Task<ReviewPhotoAccessState> GetPhotoAccessStateAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return ReviewPhotoAccessState.Unreferenced;
        }

        var trimmed = token.Trim();
        using var scope = efCoreScopeProvider.CreateScope();
        var state = await scope.ExecuteWithContextAsync(async db =>
        {
            var matchingReviews = await db.ProductReviews
                .AsNoTracking()
                .Where(r => r.PhotosJson != null && r.PhotosJson.Contains(trimmed))
                .Select(r => new { r.Status, r.PhotosJson })
                .ToListAsync(cancellationToken);

            var hasAnyReference = false;
            foreach (var review in matchingReviews)
            {
                var parsed = photoService.ParsePhotosJson(review.PhotosJson);
                if (!parsed.Any(p => string.Equals(p.StorageToken?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                hasAnyReference = true;
                if (review.Status == ReviewStatus.Approved)
                {
                    return ReviewPhotoAccessState.Approved;
                }
            }

            return hasAnyReference
                ? ReviewPhotoAccessState.Unapproved
                : ReviewPhotoAccessState.Unreferenced;
        });
        scope.Complete();
        return state;
    }

    private async Task<bool> IsPhotoTokenReferencedAsync(
        MerchelloDbContext db,
        string token,
        CancellationToken cancellationToken)
    {
        var trimmed = token.Trim();
        var candidates = await db.ProductReviews
            .AsNoTracking()
            .Where(r => r.PhotosJson != null && r.PhotosJson.Contains(trimmed))
            .Select(r => r.PhotosJson)
            .ToListAsync(cancellationToken);

        foreach (var photosJson in candidates)
        {
            var parsed = photoService.ParsePhotosJson(photosJson);
            if (parsed.Any(p => string.Equals(p.StorageToken?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsInvoiceQualifiedForVerifiedReview(Invoice invoice)
    {
        var payments = invoice.Payments ?? [];
        var hasPurchaseOrder = !string.IsNullOrWhiteSpace(invoice.PurchaseOrder);

        if (paymentService != null)
        {
            var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            if (hasPurchaseOrder)
            {
                return status.Status is not InvoicePaymentStatus.Refunded and not InvoicePaymentStatus.ChargedBack;
            }

            var hasCapturedPayment = payments.Any(p =>
                p.PaymentSuccess &&
                p.PaymentType == PaymentType.Payment &&
                p.CaptureStatus == PaymentCaptureStatus.Captured);

            return hasCapturedPayment &&
                   status.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.PartiallyRefunded;
        }

        if (hasPurchaseOrder)
        {
            var poRefunded = payments
                .Where(p => p.PaymentSuccess &&
                            (p.PaymentType == PaymentType.Refund ||
                             p.PaymentType == PaymentType.PartialRefund ||
                             p.PaymentType == PaymentType.Chargeback))
                .Sum(p => Math.Abs(p.Amount));
            return invoice.Total <= 0m || poRefunded < invoice.Total;
        }

        var paid = payments
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount);
        var reversed = payments
            .Where(p => p.PaymentSuccess &&
                        (p.PaymentType == PaymentType.Refund ||
                         p.PaymentType == PaymentType.PartialRefund ||
                         p.PaymentType == PaymentType.Chargeback))
            .Sum(p => Math.Abs(p.Amount));

        var hasAnyCaptured = payments.Any(p =>
            p.PaymentSuccess &&
            p.PaymentType == PaymentType.Payment &&
            p.CaptureStatus == PaymentCaptureStatus.Captured);
        if (!hasAnyCaptured)
        {
            return false;
        }

        var net = paid - reversed;
        return invoice.Total <= 0m
            ? reversed <= 0m
            : net > 0m && (reversed == 0m ? net >= invoice.Total : net < paid);
    }

    internal static bool IsCustomerReviewUniqueConstraintViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("IX_merchelloProductReviews_ProductRootId_CustomerId_Global", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("IX_merchelloProductReviews_StoreId_ProductRootId_CustomerId", StringComparison.OrdinalIgnoreCase) ||
               (message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) &&
                message.Contains("merchelloProductReviews", StringComparison.OrdinalIgnoreCase) &&
                message.Contains("CustomerId", StringComparison.OrdinalIgnoreCase));
    }

    private Guid ResolveCacheStoreId() =>
        storeContext is { IsAllStoresScope: false, CurrentStoreId: var id } && id != Guid.Empty
            ? id
            : Guid.Empty;

    private static TimeSpan ResolveProviderCacheTtl(Providers.Models.RegisteredReviewProvider? active)
    {
        if (active == null || active.Metadata.SupportsNativeReviews)
        {
            return NativeReadCacheTtl;
        }

        var configured = active.Configuration?.GetValue("cacheTtlMinutes");
        if (int.TryParse(configured, out var minutes) && minutes is >= 1 and <= 1440)
        {
            return TimeSpan.FromMinutes(minutes);
        }

        return TimeSpan.FromMinutes(30);
    }

    private async Task<(string? Sku, string? Slug)> ResolveProductLookupAsync(Guid productRootId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
            await db.RootProducts
                .AsNoTracking()
                .Where(p => p.Id == productRootId)
                .Select(p => new
                {
                    p.RootUrl,
                    Sku = p.Products.OrderByDescending(v => v.Default).Select(v => v.Sku).FirstOrDefault()
                })
                .FirstOrDefaultAsync(ct));
        scope.Complete();

        return (data?.Sku, data?.RootUrl);
    }

    private void CollectLocalPhotoTokens(string? photosJson, List<string> target)
    {
        foreach (var photo in photoService.ParsePhotosJson(photosJson))
        {
            if (!string.IsNullOrWhiteSpace(photo.StorageToken) && photoService.IsValidToken(photo.StorageToken))
            {
                target.Add(photo.StorageToken);
            }
        }
    }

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

            if (string.IsNullOrWhiteSpace(url) || !IsSafePhotoUrl(url))
            {
                continue;
            }

            result.Add(new ReviewPhotoDto
            {
                Id = string.IsNullOrWhiteSpace(d.Id) ? (d.StorageToken ?? d.MediaKey?.ToString("N") ?? Guid.NewGuid().ToString("N")) : d.Id,
                Url = url.Trim(),
                AltText = d.AltText
            });
        }

        return result;
    }

    internal static bool IsSafePhotoUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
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

    private ReviewAdminDto MapToAdminDto(ProductReview review, string productName, string? productUrl) =>
        new()
        {
            Id = review.Id,
            StoreId = review.StoreId,
            ProductRootId = review.ProductRootId,
            ProductName = productName,
            ProductUrl = string.IsNullOrWhiteSpace(productUrl) ? null : "/" + productUrl.TrimStart('/'),
            ProductId = review.ProductId,
            CustomerId = review.CustomerId,
            InvoiceId = review.InvoiceId,
            OrderId = review.OrderId,
            AuthorName = review.AuthorName,
            AuthorEmail = review.AuthorEmail,
            ReviewerLocation = review.ReviewerLocation,
            VariantSummary = review.VariantSummary,
            Rating = review.Rating,
            Title = review.Title,
            Body = review.Body,
            Status = review.Status,
            StatusLabel = GetStatusLabel(review.Status),
            StatusCssClass = GetStatusCssClass(review.Status),
            IsVerifiedBuyer = review.IsVerifiedBuyer,
            HelpfulYesCount = review.HelpfulYesCount,
            HelpfulNoCount = review.HelpfulNoCount,
            MerchantReply = review.MerchantReply,
            MerchantReplyDateUtc = review.MerchantReplyDateUtc,
            MerchantReplyAuthorName = review.MerchantReplyAuthorName,
            Photos = MapPhotos(review.PhotosJson),
            SourceProvider = review.SourceProvider,
            ExternalReviewId = review.ExternalReviewId,
            DateReviewedUtc = review.DateReviewedUtc,
            DateCreatedUtc = review.DateCreatedUtc,
            DateUpdatedUtc = review.DateUpdatedUtc,
            IsAnonymized = review.IsAnonymized
        };

    private static string GetStatusLabel(ReviewStatus status) => status switch
    {
        ReviewStatus.Approved => "Approved",
        ReviewStatus.Rejected => "Rejected",
        ReviewStatus.Spam => "Spam",
        _ => "Pending"
    };

    private static string GetStatusCssClass(ReviewStatus status) => status switch
    {
        ReviewStatus.Approved => Constants.StatusLabels.CssClasses.Positive,
        ReviewStatus.Rejected => Constants.StatusLabels.CssClasses.Cancelled,
        ReviewStatus.Spam => Constants.StatusLabels.CssClasses.Cancelled,
        _ => Constants.StatusLabels.CssClasses.Warning
    };

    private static List<ReviewInvitationProductItem> ParseInvitationItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<ReviewInvitationProductItem>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task PublishReviewNotificationSafelyAsync<TNotification>(TNotification notification)
        where TNotification : Notifications.Base.MerchelloNotification
    {
        try
        {
            await notificationPublisher.PublishAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed publishing {NotificationType}.", typeof(TNotification).Name);
        }
    }
}
