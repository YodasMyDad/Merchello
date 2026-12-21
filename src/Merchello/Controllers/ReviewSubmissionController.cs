using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Standalone host-overridable MVC controller for tokenized multi-item review submission (/reviews/submit/{token})
/// and RFC 8058 one-click review invitation opt-out (/reviews/unsubscribe).
/// </summary>
public class ReviewSubmissionController(
    IReviewService reviewService,
    IMerchelloStoreSettingsService storeSettingsService,
    IStoreContext? storeContext = null,
    IRateLimiter? rateLimiter = null) : Controller
{
    private const int MaxSubmitPageAttemptsPerMinute = 30;
    private const int MaxUnsubscribeAttemptsPerMinute = 20;

    [HttpGet("reviews/submit/{token}")]
    [HttpGet("{storePrefix}/reviews/submit/{token}")]
    [HttpGet("{storePrefix1}/{storePrefix2}/reviews/submit/{token}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Submit(string token, CancellationToken ct)
    {
        ApplySensitiveTokenHeaders();

        if (!MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        if (rateLimiter != null)
        {
            var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
            var rateResult = rateLimiter.TryAcquire(
                $"review-submit-page:{clientIp}",
                MaxSubmitPageAttemptsPerMinute,
                TimeSpan.FromMinutes(1));
            if (!rateResult.IsAllowed)
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests. Please try again shortly.");
            }
        }

        var invitation = await reviewService.GetInvitationByTokenAsync(token, ct);
        var vm = new ReviewSubmissionViewModel
        {
            Token = token,
            Invitation = invitation,
            StoreHomeUrl = StoreRoutingHelper.BuildStoreHomeUrl(HttpContext),
            StoreKey = storeContext?.CurrentStoreKey ?? string.Empty
        };

        return View("Reviews/Submit", vm);
    }

    [HttpGet("reviews/unsubscribe")]
    [HttpGet("{storePrefix}/reviews/unsubscribe")]
    [HttpGet("{storePrefix1}/{storePrefix2}/reviews/unsubscribe")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Unsubscribe([FromQuery] string? token, CancellationToken ct)
    {
        ApplySensitiveTokenHeaders();

        if (!MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var storeName = ResolveStoreName(runtimeSettings.Merchello.Store?.Name);
        var storeHomeUrl = StoreRoutingHelper.BuildStoreHomeUrl(HttpContext);

        if (string.IsNullOrWhiteSpace(token))
        {
            return View("Reviews/Unsubscribe", new ReviewUnsubscribeViewModel
            {
                Token = null,
                IsProcessed = true,
                IsSuccess = false,
                Message = "This unsubscribe link is missing a valid token.",
                StoreName = storeName,
                StoreHomeUrl = storeHomeUrl
            });
        }

        return View("Reviews/Unsubscribe", new ReviewUnsubscribeViewModel
        {
            Token = token,
            IsProcessed = false,
            IsSuccess = false,
            Message = "Click the button below to stop receiving review request emails for this order.",
            StoreName = storeName,
            StoreHomeUrl = storeHomeUrl
        });
    }

    [HttpPost("reviews/unsubscribe")]
    [HttpPost("{storePrefix}/reviews/unsubscribe")]
    [HttpPost("{storePrefix1}/{storePrefix2}/reviews/unsubscribe")]
    [IgnoreAntiforgeryToken]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> ConfirmUnsubscribe(
        [FromQuery] string? token,
        [FromForm(Name = "token")] string? formToken,
        CancellationToken ct)
    {
        ApplySensitiveTokenHeaders();

        if (!MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        if (rateLimiter != null)
        {
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var rateResult = rateLimiter.TryAcquire(
                $"review-unsubscribe:{clientIp}",
                MaxUnsubscribeAttemptsPerMinute,
                TimeSpan.FromMinutes(1));
            if (!rateResult.IsAllowed)
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests. Please try again shortly.");
            }
        }

        var effectiveToken = !string.IsNullOrWhiteSpace(formToken) ? formToken : token;
        var success = !string.IsNullOrWhiteSpace(effectiveToken) &&
                      await reviewService.OptOutInvitationAsync(effectiveToken, ct);

        // RFC 8058 one-click email clients expect 200 OK JSON/plain response
        if (Request.HasFormContentType &&
            string.Equals(Request.Form["List-Unsubscribe"].ToString(), "One-Click", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { unsubscribed = success });
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var storeName = ResolveStoreName(runtimeSettings.Merchello.Store?.Name);

        return View("Reviews/Unsubscribe", new ReviewUnsubscribeViewModel
        {
            Token = effectiveToken,
            IsProcessed = true,
            IsSuccess = success,
            Message = success
                ? "You have been unsubscribed from further review reminder emails for this order."
                : "This unsubscribe link is invalid or has already been processed.",
            StoreName = storeName,
            StoreHomeUrl = StoreRoutingHelper.BuildStoreHomeUrl(HttpContext)
        });
    }

    private static string ResolveStoreName(string? configuredName) =>
        string.IsNullOrWhiteSpace(configuredName) ? "Store" : configuredName.Trim();

    private void ApplySensitiveTokenHeaders()
    {
        if (Response == null)
        {
            return;
        }

        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }

    private bool MatchesActiveStorePrefix()
    {
        var routeValues = RouteData?.Values;
        var storePrefix = routeValues != null && routeValues.TryGetValue("storePrefix", out var p) ? p?.ToString() : null;
        var storePrefix1 = routeValues != null && routeValues.TryGetValue("storePrefix1", out var p1) ? p1?.ToString() : null;
        var storePrefix2 = routeValues != null && routeValues.TryGetValue("storePrefix2", out var p2) ? p2?.ToString() : null;

        var rawPrefix = !string.IsNullOrEmpty(storePrefix1) && !string.IsNullOrEmpty(storePrefix2)
            ? $"/{storePrefix1}/{storePrefix2}"
            : !string.IsNullOrEmpty(storePrefix)
                ? $"/{storePrefix}"
                : string.Empty;

        var routePrefix = StoreRoutingHelper.NormalizePathPrefix(rawPrefix);
        if (string.IsNullOrEmpty(routePrefix))
        {
            return true;
        }

        var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        return !string.IsNullOrEmpty(stashedPrefix) &&
               string.Equals(routePrefix, stashedPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
