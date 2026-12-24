using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Web;

namespace Merchello.Controllers;

/// <summary>
/// Handles browser confirmation (GET/POST) and RFC 8058 List-Unsubscribe-Post one-click opt-outs
/// for Back-in-Stock Waitlist alert emails at <c>/waitlist/unsubscribe</c>.
/// Renders the host-overridable Razor view <c>Waitlist/Unsubscribe</c>.
/// </summary>
[Route("waitlist/unsubscribe")]
[Route("{storePrefix}/waitlist/unsubscribe")]
[Route("{storePrefix1}/{storePrefix2}/waitlist/unsubscribe")]
public class BackInStockUnsubscribeController(
    IBackInStockService backInStockService,
    IRateLimiter rateLimiter,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : Controller
{
    public const string ViewName = "Waitlist/Unsubscribe";
    private const int MaxUnsubscribeAttemptsPerMinute = 20;

    /// <summary>
    /// View model for the host-overridable Back-in-Stock Waitlist unsubscribe page.
    /// </summary>
    public sealed class WaitlistUnsubscribeViewModel
    {
        public string? Token { get; init; }
        public bool IsProcessed { get; init; }
        public bool IsSuccess { get; init; }
        public string Heading { get; init; } = string.Empty;
        public string? HeadingKey { get; init; }
        public string Message { get; init; } = string.Empty;
        public string? MessageKey { get; init; }
        public string? ItemLabel { get; init; }
        public string StoreName { get; init; } = "Store";
        public string StoreHomeUrl { get; init; } = "/";
    }

    /// <summary>
    /// Renders a confirmation page so email link scanners/prefetchers do not accidentally unsubscribe shoppers on GET.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] string? token, CancellationToken ct)
    {
        ApplySensitiveHeaders();

        var routePrefix = ResolveRoutePrefix();
        if (!string.IsNullOrEmpty(routePrefix))
        {
            var activePrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
            if (!string.Equals(routePrefix, activePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return NotFound();
            }
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var limit = rateLimiter.TryAcquire($"waitlist-unsub-get:{ip}", 30, TimeSpan.FromMinutes(1));
        if (!limit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests. Please try again shortly.");
        }

        var storeName = await ResolveStoreNameAsync(ct);
        var homeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor);

        if (string.IsNullOrWhiteSpace(token))
        {
            return RenderPage(storeName, homeUrl, token: null, isProcessed: true, isSuccess: false,
                heading: "Invalid Unsubscribe Link",
                headingKey: "waitlist.invalidLinkHeading",
                message: "This unsubscribe link is missing a valid token.",
                messageKey: "waitlist.invalidLinkMessage");
        }

        var subscription = await backInStockService.ValidateUnsubscribeTokenAsync(token, ct);
        if (subscription == null)
        {
            return RenderPage(storeName, homeUrl, token: null, isProcessed: true, isSuccess: false,
                heading: "Link Expired or Already Used",
                headingKey: "waitlist.expiredLinkHeading",
                message: "This unsubscribe link is invalid or has already been processed.",
                messageKey: "waitlist.expiredLinkMessage");
        }

        var itemLabel = string.IsNullOrWhiteSpace(subscription.VariantName)
            ? subscription.ProductName
            : $"{subscription.ProductName} ({subscription.VariantName})";

        return RenderPage(storeName, homeUrl, token: token, isProcessed: false, isSuccess: false,
            heading: "Unsubscribe from Back-in-Stock Alert",
            headingKey: "waitlist.unsubscribeHeading",
            message: $"Confirm below to stop receiving restock notifications for {itemLabel}.",
            messageKey: "waitlist.unsubscribeConfirmMessage",
            itemLabel: itemLabel);
    }

    /// <summary>
    /// Processes unsubscribe requests from both the confirmation form and RFC 8058 mail clients (List-Unsubscribe=One-Click).
    /// </summary>
    [HttpPost("")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Confirm([FromQuery] string? token, [FromForm(Name = "token")] string? formToken, CancellationToken ct)
    {
        ApplySensitiveHeaders();

        var routePrefix = ResolveRoutePrefix();
        if (!string.IsNullOrEmpty(routePrefix))
        {
            var activePrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
            if (!string.Equals(routePrefix, activePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return NotFound();
            }
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var limit = rateLimiter.TryAcquire($"waitlist-unsub:{ip}", MaxUnsubscribeAttemptsPerMinute, TimeSpan.FromMinutes(1));
        if (!limit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests. Please try again shortly.");
        }

        var effectiveToken = !string.IsNullOrWhiteSpace(formToken) ? formToken : token;
        var result = await backInStockService.UnsubscribeByTokenAsync(effectiveToken ?? string.Empty, ct);
        var message = result.Messages
            .FirstOrDefault(m => m.ResultMessageType == (result.Success ? ResultMessageType.Success : ResultMessageType.Error))
            ?.Message ?? (result.Success ? "You have been unsubscribed." : "This unsubscribe link is invalid or has expired.");

        var isOneClick = Request.HasFormContentType &&
                         string.Equals(Request.Form["List-Unsubscribe"].ToString(), "One-Click", StringComparison.OrdinalIgnoreCase);
        if (isOneClick)
        {
            return result.Success
                ? Ok(new { success = true, message })
                : BadRequest(new { success = false, message });
        }

        var storeName = await ResolveStoreNameAsync(ct);
        var homeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor);
        return RenderPage(storeName, homeUrl, token: null, isProcessed: true, isSuccess: result.Success,
            heading: result.Success ? "Unsubscribed" : "Unable to Unsubscribe",
            headingKey: result.Success ? "waitlist.unsubscribedHeading" : "waitlist.unableToUnsubscribeHeading",
            message: message);
    }

    private void ApplySensitiveHeaders()
    {
        if (Response == null) return;
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private async Task<string> ResolveStoreNameAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            try
            {
#pragma warning disable MERCH048 // Only the page heading. The shopper is already unsubscribed and must see that.
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
#pragma warning restore MERCH048
                if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store?.Name))
                {
                    return runtime.Merchello.Store.Name;
                }
            }
            catch
            {
                // Fall back to generic heading
            }
        }

        return "Store";
    }

    private ViewResult RenderPage(
        string storeName,
        string homeUrl,
        string? token,
        bool isProcessed,
        bool isSuccess,
        string heading,
        string? headingKey,
        string message,
        string? messageKey = null,
        string? itemLabel = null)
    {
        var model = new WaitlistUnsubscribeViewModel
        {
            StoreName = storeName,
            StoreHomeUrl = homeUrl,
            Token = token,
            IsProcessed = isProcessed,
            IsSuccess = isSuccess,
            Heading = heading,
            HeadingKey = headingKey,
            Message = message,
            MessageKey = messageKey,
            ItemLabel = itemLabel
        };

        return View(ViewName, model);
    }

    private string? ResolveRoutePrefix()
    {
        var routeValues = RouteData?.Values;
        if (routeValues == null)
        {
            return null;
        }

        var p1 = routeValues["storePrefix"]?.ToString()
            ?? routeValues["storePrefix1"]?.ToString();
        var p2 = routeValues["storePrefix2"]?.ToString();
        if (string.IsNullOrWhiteSpace(p1))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(p2)
            ? StoreRoutingHelper.NormalizePathPrefix(p1)
            : StoreRoutingHelper.NormalizePathPrefix($"{p1}/{p2}");
    }
}
