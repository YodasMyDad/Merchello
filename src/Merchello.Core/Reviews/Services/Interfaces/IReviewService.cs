using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Reviews.Services.Interfaces;

/// <summary>
/// Core service orchestrating storefront product/store reviews, moderation, merchant replies, voting, and invitations.
/// </summary>
public interface IReviewService
{
    Task<ReviewSummaryDto> GetProductSummaryAsync(
        Guid productRootId,
        CancellationToken cancellationToken = default);

    Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters parameters,
        CancellationToken cancellationToken = default);

    Task<StoreReviewCarouselDto> GetStoreReviewsCarouselAsync(
        int count = 6,
        int minRating = 4,
        CancellationToken cancellationToken = default);

    Task<CrudResult<ProductReviewDto>> SubmitReviewAsync(
        SubmitReviewParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<ReviewVoteResultDto>> VoteHelpfulAsync(
        VoteReviewParameters parameters,
        CancellationToken cancellationToken = default);

    Task<ReviewInvitationPageDto?> GetInvitationByTokenAsync(
        string rawToken,
        CancellationToken cancellationToken = default);

    Task<bool> OptOutInvitationAsync(
        string rawToken,
        CancellationToken cancellationToken = default);

    // Backoffice moderation & KPIs
    Task<ReviewAdminPageDto> QueryReviewsAsync(
        ReviewQueryParameters parameters,
        CancellationToken cancellationToken = default);

    Task<ReviewAdminDto?> GetReviewByIdAsync(
        Guid reviewId,
        CancellationToken cancellationToken = default);

    Task<StoreReviewSummaryDto> GetStoreSummaryAsync(
        CancellationToken cancellationToken = default);

    Task<CrudResult<ReviewAdminDto>> ModerateReviewAsync(
        ModerateReviewParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<int>> BulkModerateReviewsAsync(
        IReadOnlyCollection<Guid> reviewIds,
        ReviewStatus status,
        CancellationToken cancellationToken = default);

    Task<CrudResult<ReviewAdminDto>> SaveMerchantReplyAsync(
        SaveMerchantReplyParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<bool>> DeleteReviewAsync(
        Guid reviewId,
        CancellationToken cancellationToken = default);

    Task<CrudResult<int>> BulkDeleteReviewsAsync(
        IReadOnlyCollection<Guid> reviewIds,
        CancellationToken cancellationToken = default);

    Task InvalidateReviewsCacheAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the public visibility state of a locally uploaded review photo token across all stores.
    /// </summary>
    Task<ReviewPhotoAccessState> GetPhotoAccessStateAsync(
        string token,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ReviewPhotoAccessState.Unreferenced);
}
