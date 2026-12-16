using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// Public storefront API for reading product/store reviews, submitting verified reviews, uploading review photos,
/// and casting helpfulness votes.
/// </summary>
[ApiController]
[Route("api/merchello/storefront/reviews")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class StorefrontReviewsApiController(
    IReviewService reviewService,
    IReviewPhotoService photoService,
    IMerchelloStoreSettingsService storeSettingsService,
    IRateLimiter rateLimiter,
    IMemberManager? memberManager = null,
    ICustomerService? customerService = null) : ControllerBase
{
    private const int MaxReviewSubmissionsPerMinute = 3;
    private const int MaxReviewSubmissionsPerHour = 12;
    private const int MaxPhotoUploadsPerMinute = 12;
    private const int MaxPhotoUploadsPerHour = 60;
    private const int MaxVotesPerMinute = 60;

    [HttpGet("products/{productRootId:guid}/summary")]
    [ProducesResponseType<ReviewSummaryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductSummary(
        Guid productRootId,
        CancellationToken cancellationToken = default)
    {
        var summary = await reviewService.GetProductSummaryAsync(productRootId, cancellationToken);
        return Ok(summary);
    }

    [HttpGet("products/{productRootId:guid}")]
    [ProducesResponseType<ProductReviewPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductReviews(
        Guid productRootId,
        [FromQuery] StorefrontReviewQueryDto query,
        CancellationToken cancellationToken = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var defaultSort = Enum.IsDefined(runtimeSettings.Reviews.DefaultSort)
            ? runtimeSettings.Reviews.DefaultSort
            : ReviewSortOrder.MostRecent;
        var sortBy = query.SortBy is { } requestedSort && Enum.IsDefined(requestedSort)
            ? requestedSort
            : defaultSort;

        var page = await reviewService.GetProductReviewsAsync(new StorefrontReviewQueryParameters
        {
            ProductRootId = productRootId,
            Rating = query.Rating,
            VerifiedOnly = query.VerifiedOnly ?? false,
            WithPhotosOnly = query.WithPhotosOnly ?? false,
            SortBy = sortBy,
            Page = query.Page,
            PageSize = query.PageSize
        }, cancellationToken);

        return Ok(page);
    }

    [HttpGet("store")]
    [ProducesResponseType<StoreReviewCarouselDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStoreReviews(
        [FromQuery] int count = 6,
        [FromQuery] int minRating = 4,
        CancellationToken cancellationToken = default)
    {
        var carousel = await reviewService.GetStoreReviewsCarouselAsync(count, minRating, cancellationToken);
        return Ok(carousel);
    }

    [HttpPost]
    [ProducesResponseType<ProductReviewDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> SubmitReview(
        [FromBody] CreateProductReviewDto request,
        CancellationToken cancellationToken = default)
    {
        var ip = GetClientIp();
        if (!rateLimiter.TryAcquire($"review-submit:min:{ip}", MaxReviewSubmissionsPerMinute, TimeSpan.FromMinutes(1)).IsAllowed ||
            !rateLimiter.TryAcquire($"review-submit:hr:{ip}", MaxReviewSubmissionsPerHour, TimeSpan.FromHours(1)).IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Too many review submissions. Please try again later." });
        }

        var customer = await TryGetAuthenticatedCustomerAsync(cancellationToken);

        var result = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = request.ProductRootId,
            ProductId = request.ProductId,
            AuthenticatedCustomerId = customer?.Id,
            AuthenticatedCustomerEmail = customer?.Email,
            AuthorName = request.AuthorName,
            AuthorEmail = request.AuthorEmail,
            ReviewerLocation = request.ReviewerLocation,
            VariantSummary = request.VariantSummary,
            Rating = request.Rating,
            Title = request.Title,
            Body = request.Body,
            PhotoTokens = request.PhotoTokens,
            InvitationToken = request.InvitationToken,
            WebsiteHoneypot = request.Website
        }, cancellationToken);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new
            {
                message = result.Messages.FirstOrDefault()?.Message ?? "Unable to submit product review."
            });
        }

        return StatusCode(StatusCodes.Status201Created, result.ResultObject);
    }

    [HttpPost("photos")]
    [RequestSizeLimit(22_020_096)]
    [RequestFormLimits(MultipartBodyLengthLimit = 22_020_096)]
    [ProducesResponseType<ReviewPhotoUploadResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> UploadPhoto(
        IFormFile? file,
        [FromQuery] string? invitationToken = null,
        CancellationToken cancellationToken = default)
    {
        var ip = GetClientIp();
        if (!rateLimiter.TryAcquire($"review-photo:min:{ip}", MaxPhotoUploadsPerMinute, TimeSpan.FromMinutes(1)).IsAllowed ||
            !rateLimiter.TryAcquire($"review-photo:hr:{ip}", MaxPhotoUploadsPerHour, TimeSpan.FromHours(1)).IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Too many photo uploads. Please try again shortly." });
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        if (!runtimeSettings.Reviews.Enabled || !runtimeSettings.Reviews.AllowPhotoUploads)
        {
            return BadRequest(new { message = "Photo uploads are disabled for this store." });
        }

        if (!runtimeSettings.Reviews.AllowGuestReviews || runtimeSettings.Reviews.RequireVerifiedToReview)
        {
            var customer = await TryGetAuthenticatedCustomerAsync(cancellationToken);
            if (customer == null)
            {
                var token = ResolvePhotoUploadInvitationToken(invitationToken);
                var invitation = !string.IsNullOrWhiteSpace(token)
                    ? await reviewService.GetInvitationByTokenAsync(token, cancellationToken)
                    : null;
                if (invitation == null || invitation.IsExpired || invitation.IsCompleted)
                {
                    return StatusCode(
                        StatusCodes.Status401Unauthorized,
                        new { message = "Please sign in or use a valid review invitation link to upload photos." });
                }
            }
        }

        if (file == null)
        {
            return BadRequest(new { message = "Photo file is required." });
        }

        await using var stream = file.OpenReadStream();
        var uploadResult = await photoService.UploadPhotoAsync(new UploadReviewPhotoParameters
        {
            Content = stream,
            FileName = file.FileName,
            ContentType = file.ContentType,
            Length = file.Length,
            MaxSizeMb = runtimeSettings.Reviews.MaxPhotoSizeMb
        }, cancellationToken);

        if (!uploadResult.Success || uploadResult.ResultObject == null)
        {
            return BadRequest(new
            {
                message = uploadResult.Messages.FirstOrDefault()?.Message ?? "Photo upload failed."
            });
        }

        return Ok(uploadResult.ResultObject);
    }

    [HttpGet("photos/{token}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPhoto(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (!photoService.IsValidToken(token))
        {
            return NotFound();
        }

        var photo = await photoService.ReadPhotoAsync(token, cancellationToken);
        if (photo == null)
        {
            return NotFound();
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
        return File(photo.Value.Content, photo.Value.ContentType);
    }

    [HttpPost("{reviewId:guid}/vote")]
    [ProducesResponseType<ReviewVoteResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> VoteHelpful(
        Guid reviewId,
        [FromBody] ReviewVoteDto request,
        CancellationToken cancellationToken = default)
    {
        var ip = GetClientIp();
        if (!rateLimiter.TryAcquire($"review-vote:min:{ip}", MaxVotesPerMinute, TimeSpan.FromMinutes(1)).IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Too many votes. Please try again shortly." });
        }

        var customer = await TryGetAuthenticatedCustomerAsync(cancellationToken);
        var voterIdentifier = customer != null ? $"cust:{customer.Id:N}" : $"ip:{ip}";

        var result = await reviewService.VoteHelpfulAsync(new VoteReviewParameters
        {
            ReviewId = reviewId,
            VoterIdentifier = voterIdentifier,
            IsHelpful = request.IsHelpful
        }, cancellationToken);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new
            {
                message = result.Messages.FirstOrDefault()?.Message ?? "Unable to record vote."
            });
        }

        return Ok(result.ResultObject);
    }

    private string GetClientIp() =>
        HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private string? ResolvePhotoUploadInvitationToken(string? queryToken)
    {
        if (!string.IsNullOrWhiteSpace(queryToken))
        {
            return queryToken.Trim();
        }

        if (Request.Headers.TryGetValue("X-Merchello-Review-Invitation-Token", out var headerToken) &&
            !string.IsNullOrWhiteSpace(headerToken))
        {
            return headerToken.ToString().Trim();
        }

        if (Request.HasFormContentType &&
            Request.Form.TryGetValue("invitationToken", out var formToken) &&
            !string.IsNullOrWhiteSpace(formToken))
        {
            return formToken.ToString().Trim();
        }

        return null;
    }

    private async Task<Customer?> TryGetAuthenticatedCustomerAsync(CancellationToken ct)
    {
        if (memberManager == null || customerService == null)
        {
            return null;
        }

        try
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member == null)
            {
                return null;
            }

            var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
            return customer is { IsAnonymized: false } ? customer : null;
        }
        catch
        {
            return null;
        }
    }
}
