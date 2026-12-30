using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API controller for moderating product reviews, viewing store review KPIs, and posting merchant replies.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ReviewsApiController(
    IReviewService reviewService,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null) : MerchelloApiControllerBase
{
    // The name of an author is public, the address is not.
    private bool CanViewCustomers => currentUserPermissionService.CanViewCustomers();

    [HttpGet("reviews")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsRead)]
    [ProducesResponseType<ReviewAdminPageDto>(StatusCodes.Status200OK)]
    public async Task<ReviewAdminPageDto> QueryReviews(
        [FromQuery] ReviewQueryDto query,
        CancellationToken cancellationToken = default)
    {
        var page = await reviewService.QueryReviewsAsync(new ReviewQueryParameters
        {
            Status = query.Status,
            ProductRootId = query.ProductRootId,
            Rating = query.Rating,
            VerifiedOnly = query.VerifiedOnly,
            WithPhotosOnly = query.WithPhotosOnly,
            Search = query.Search,
            CanSearchCustomerEmail = CanViewCustomers,
            SortBy = query.SortBy,
            Page = query.Page,
            PageSize = query.PageSize
        }, cancellationToken);
        foreach (var review in page.Items)
        {
            HideCustomer(review);
        }

        return page;
    }

    [HttpGet("reviews/summary")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsRead)]
    [ProducesResponseType<StoreReviewSummaryDto>(StatusCodes.Status200OK)]
    public async Task<StoreReviewSummaryDto> GetStoreSummary(CancellationToken cancellationToken = default)
    {
        return await reviewService.GetStoreSummaryAsync(cancellationToken);
    }

    [HttpGet("reviews/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsRead)]
    [ProducesResponseType<ReviewAdminDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReview(Guid id, CancellationToken cancellationToken = default)
    {
        var review = await reviewService.GetReviewByIdAsync(id, cancellationToken);
        return review == null ? NotFound() : Ok(HideCustomer(review));
    }

    [HttpPut("reviews/{id:guid}/status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsWrite)]
    [ProducesResponseType<ReviewAdminDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ModerateReview(
        Guid id,
        [FromBody] ModerateReviewDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await reviewService.ModerateReviewAsync(new ModerateReviewParameters
        {
            ReviewId = id,
            Status = request.Status
        }, cancellationToken);

        if (!result.Success || result.ResultObject == null)
        {
            return NotFound(new { message = result.Messages.FirstOrDefault()?.Message ?? "Review not found." });
        }

        return Ok(HideCustomer(result.ResultObject));
    }

    [HttpPost("reviews/bulk-status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkModerate(
        [FromBody] BulkModerateReviewsDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await reviewService.BulkModerateReviewsAsync(request.ReviewIds, request.Status, cancellationToken);
        return Ok(new { updatedCount = result.ResultObject });
    }

    [HttpPut("reviews/{id:guid}/reply")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsWrite)]
    [ProducesResponseType<ReviewAdminDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveReply(
        Guid id,
        [FromBody] SaveMerchantReplyDto request,
        CancellationToken cancellationToken = default)
    {
        var authorName = !string.IsNullOrWhiteSpace(request.AuthorName)
            ? request.AuthorName
            : backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser?.Name;

        var result = await reviewService.SaveMerchantReplyAsync(new SaveMerchantReplyParameters
        {
            ReviewId = id,
            Reply = request.Reply,
            AuthorName = authorName
        }, cancellationToken);

        if (!result.Success || result.ResultObject == null)
        {
            return NotFound(new { message = result.Messages.FirstOrDefault()?.Message ?? "Review not found." });
        }

        return Ok(HideCustomer(result.ResultObject));
    }

    [HttpDelete("reviews/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteReview(Guid id, CancellationToken cancellationToken = default)
    {
        var result = await reviewService.DeleteReviewAsync(id, cancellationToken);
        if (!result.Success)
        {
            return NotFound();
        }

        return NoContent();
    }

    [HttpPost("reviews/bulk-delete")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ReviewsWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkDelete(
        [FromBody] BulkDeleteReviewsDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await reviewService.BulkDeleteReviewsAsync(request.ReviewIds, cancellationToken);
        return Ok(new { deletedCount = result.ResultObject });
    }

    private ReviewAdminDto HideCustomer(ReviewAdminDto review)
    {
        if (!CanViewCustomers)
        {
            review.AuthorEmail = CustomerDataMask.Email(review.AuthorEmail);
        }

        return review;
    }
}
