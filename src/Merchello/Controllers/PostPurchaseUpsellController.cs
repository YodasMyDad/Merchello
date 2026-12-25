using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Services;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Merchello.Controllers;

/// <summary>
/// Storefront API for post-purchase upsell flows.
/// </summary>
[Route("api/merchello/checkout/post-purchase")]
[ApiController]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class PostPurchaseUpsellController(
    IPostPurchaseUpsellService postPurchaseService,
    IMediaService mediaService,
    MediaUrlGeneratorCollection mediaUrlGenerators,
    IDataProtectionProvider dataProtectionProvider,
    IInvoiceService invoiceService,
    ICustomerService customerService,
    IMemberManager memberManager,
    ILogger<PostPurchaseUpsellController> logger,
    ICheckoutPaymentGuardService? guardService = null,
    IMediaUrlResolver? mediaUrlResolver = null,
    IStoreContext? storeContext = null,
    IRateLimiter? rateLimiter = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICorsPolicyProvider? corsPolicyProvider = null) : ControllerBase
{
    /// <summary>
    /// Get available post-purchase upsells for an invoice.
    /// </summary>
    [HttpGet("{invoiceId:guid}")]
    public async Task<ActionResult<PostPurchaseUpsellsDto>> GetUpsells(
        Guid invoiceId, CancellationToken ct)
    {
        var rateLimited = CheckRateLimit("get", invoiceId, maxPerIp: 60, maxPerInvoice: 30, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
            return rateLimited;

        if (!await IsAuthorizedForInvoiceAsync(invoiceId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, "You do not have permission to access this post-purchase session.");

        var result = await postPurchaseService.GetAvailableUpsellsAsync(invoiceId, ct);
        if (result == null) return NotFound();

        // Only the account holder can be charged, and only they may see the card
        if (result.SavedPaymentMethod != null && await memberManager.GetCurrentMemberAsync() == null)
            return NotFound();

        ResolveProductImageUrls(result.Suggestions);
        return Ok(result);
    }

    /// <summary>
    /// Preview adding a post-purchase upsell item (price, tax, shipping calculation).
    /// </summary>
    [HttpPost("{invoiceId:guid}/preview")]
    public async Task<ActionResult<PostPurchasePreviewDto>> Preview(
        Guid invoiceId, [FromBody] PreviewPostPurchaseDto request, CancellationToken ct)
    {
        if (await ValidateCsrfAsync(ct) is { } csrfError)
            return csrfError;

        var rateLimited = CheckRateLimit("preview", invoiceId, maxPerIp: 60, maxPerInvoice: 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
            return rateLimited;

        if (!await IsAuthorizedForInvoiceAsync(invoiceId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, "You do not have permission to access this post-purchase session.");

        var result = await postPurchaseService.PreviewAddToOrderAsync(
            new PreviewPostPurchaseParameters
            {
                InvoiceId = invoiceId,
                ProductId = request.ProductId,
                Quantity = request.Quantity,
                Addons = request.Addons,
            }, ct);

        return result == null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// Add a post-purchase upsell item and charge the saved payment method.
    /// </summary>
    [HttpPost("{invoiceId:guid}/add")]
    public async Task<ActionResult<PostPurchaseResultDto>> AddToOrder(
        Guid invoiceId, [FromBody] AddPostPurchaseUpsellDto request, CancellationToken ct)
    {
        if (await ValidateCsrfAsync(ct) is { } csrfError)
            return csrfError;

        var rateLimited = CheckRateLimit("add", invoiceId, maxPerIp: 30, maxPerInvoice: 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
            return rateLimited;

        if (!await IsAuthorizedForInvoiceAsync(invoiceId, requireAuthenticatedOwner: true, ct))
            return StatusCode(StatusCodes.Status403Forbidden, "You do not have permission to access this post-purchase session.");

        var result = await postPurchaseService.AddToOrderAsync(
            new AddPostPurchaseUpsellParameters
            {
                InvoiceId = invoiceId,
                ProductId = request.ProductId,
                Quantity = request.Quantity,
                UpsellRuleId = request.UpsellRuleId,
                SavedPaymentMethodId = request.SavedPaymentMethodId,
                IdempotencyKey = request.IdempotencyKey,
                Addons = request.Addons,
                ShownTotal = request.ShownTotal,
            }, ct);

        if (!result.Success)
            return BadRequest(result.ErrorMessage);

        // Payment still being processed: not added yet, but not a failure either. 409 rather than a 2xx,
        // because storefronts report any 2xx from this endpoint as "added".
        return result.Data?.Success == true ? Ok(result.Data) : Conflict(result.Data);
    }

    /// <summary>
    /// Skip post-purchase upsells and release fulfillment hold.
    /// </summary>
    [HttpPost("{invoiceId:guid}/skip")]
    public async Task<ActionResult> Skip(Guid invoiceId, CancellationToken ct)
    {
        if (await ValidateCsrfAsync(ct) is { } csrfError)
            return csrfError;

        var rateLimited = CheckRateLimit("skip", invoiceId, maxPerIp: 30, maxPerInvoice: 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
            return rateLimited;

        if (!await IsAuthorizedForInvoiceAsync(invoiceId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, "You do not have permission to access this post-purchase session.");

        var result = await postPurchaseService.SkipUpsellsAsync(invoiceId, ct);
        return result.Success ? NoContent() : BadRequest(result.ErrorMessage);
    }

    private async Task<ActionResult?> ValidateCsrfAsync(CancellationToken ct) =>
        await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, ct) as ActionResult;

    private ActionResult? CheckRateLimit(string action, Guid invoiceId, int maxPerIp, int maxPerInvoice, TimeSpan window)
    {
        if (rateLimiter == null)
        {
            return null;
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var ipLimit = rateLimiter.TryAcquire($"post-purchase-ip:{action}:{clientIp}", maxPerIp, window);
        if (!ipLimit.IsAllowed)
        {
            logger.LogWarning("Post-purchase {Action} IP rate limit exceeded for IP {ClientIp}", action, clientIp);
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                success = false,
                errorMessage = "Too many requests. Please try again later."
            });
        }

        var invoiceLimit = rateLimiter.TryAcquire($"post-purchase:{action}:{clientIp}:{invoiceId}", maxPerInvoice, window);
        if (!invoiceLimit.IsAllowed)
        {
            logger.LogWarning(
                "Post-purchase {Action} rate limit exceeded for invoice {InvoiceId} from IP {ClientIp}",
                action,
                invoiceId,
                clientIp);
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                success = false,
                errorMessage = "Too many requests. Please try again later."
            });
        }

        return null;
    }

    private Task<bool> IsAuthorizedForInvoiceAsync(Guid invoiceId, CancellationToken ct)
        => IsAuthorizedForInvoiceAsync(invoiceId, requireAuthenticatedOwner: false, ct);

    private async Task<bool> IsAuthorizedForInvoiceAsync(Guid invoiceId, bool requireAuthenticatedOwner, CancellationToken ct)
    {
        var confirmationToken = Request.Cookies[StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.ConfirmationToken, storeContext)];
        if (!ConfirmationTokenHelper.TryValidateToken(dataProtectionProvider, confirmationToken, invoiceId))
        {
            logger.LogWarning(
                "Unauthorized post-purchase API access attempt for invoice {InvoiceId}. Confirmation token status: {TokenStatus}",
                invoiceId,
                string.IsNullOrWhiteSpace(confirmationToken) ? "missing" : "invalid");
            return false;
        }

        var currentMember = await memberManager.GetCurrentMemberAsync();
        if (requireAuthenticatedOwner && currentMember == null)
        {
            logger.LogWarning(
                "Unauthenticated post-purchase charge attempt blocked for invoice {InvoiceId}",
                invoiceId);
            return false;
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice != null && (guardService != null ? !guardService.IsInvoiceInActiveStore(invoice) : invoice.StoreId.HasValue))
        {
            logger.LogWarning(
                "Cross-store post-purchase API access blocked for invoice {InvoiceId}.",
                invoiceId);
            return false;
        }

        if (currentMember != null)
        {
            if (invoice != null && invoice.CustomerId != Guid.Empty)
            {
                var customer = await customerService.GetByMemberKeyAsync(currentMember.Key, ct);
                if (customer == null || customer.Id != invoice.CustomerId)
                {
                    logger.LogWarning(
                        "Authenticated member {MemberKey} attempted to access post-purchase session for invoice {InvoiceId} owned by another customer",
                        currentMember.Key,
                        invoiceId);
                    return false;
                }
            }
        }

        return true;
    }

    private void ResolveProductImageUrls(List<UpsellSuggestionDto> suggestions)
    {
        foreach (var product in suggestions.SelectMany(s => s.Products))
        {
            product.ImageUrl = ResolveMediaUrl(product.ImageUrl);
        }
    }

    private string? ResolveMediaUrl(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return null;
        if (image.StartsWith('/') || image.StartsWith("http")) return image;

        if (mediaUrlResolver != null)
        {
            var resolved = mediaUrlResolver.ResolveMediaUrl(image);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        if (Guid.TryParse(image, out var mediaKey))
        {
            var media = mediaService.GetById(mediaKey);
            if (media != null &&
                mediaUrlGenerators.TryGetMediaPath(media.ContentType.Alias, media.GetValue<string>("umbracoFile"), out var mediaPath))
            {
                return mediaPath;
            }
        }

        return null;
    }
}
