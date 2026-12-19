using System.Net;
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
    private const int MaxUnsubscribeAttemptsPerMinute = 20;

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
                message: "This unsubscribe link is missing a valid token.");
        }

        var subscription = await backInStockService.ValidateUnsubscribeTokenAsync(token, ct);
        if (subscription == null)
        {
            return RenderPage(storeName, homeUrl, token: null, isProcessed: true, isSuccess: false,
                heading: "Link Expired or Already Used",
                message: "This unsubscribe link is invalid or has already been processed.");
        }

        var itemLabel = string.IsNullOrWhiteSpace(subscription.VariantName)
            ? subscription.ProductName
            : $"{subscription.ProductName} ({subscription.VariantName})";

        return RenderPage(storeName, homeUrl, token: token, isProcessed: false, isSuccess: false,
            heading: "Unsubscribe from Back-in-Stock Alert",
            message: $"Confirm below to stop receiving restock notifications for {itemLabel}.");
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
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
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

    private ContentResult RenderPage(
        string storeName,
        string homeUrl,
        string? token,
        bool isProcessed,
        bool isSuccess,
        string heading,
        string message)
    {
        var encStore = WebUtility.HtmlEncode(storeName);
        var encHeading = WebUtility.HtmlEncode(heading);
        var encMessage = WebUtility.HtmlEncode(message);
        var encHome = WebUtility.HtmlEncode(homeUrl);
        var encToken = WebUtility.HtmlEncode(token ?? string.Empty);

        var actionHtml = !isProcessed && !string.IsNullOrWhiteSpace(token)
            ? $"<form method=\"post\" style=\"margin-top:20px;\"><input type=\"hidden\" name=\"token\" value=\"{encToken}\" /><button type=\"submit\" style=\"background:#111827;color:#fff;border:0;border-radius:6px;padding:10px 20px;font-size:15px;font-weight:600;cursor:pointer;\">Confirm Unsubscribe</button></form>"
            : $"<p style=\"margin-top:20px;\"><a href=\"{encHome}\" style=\"color:#111827;font-weight:600;\">Return to {encStore}</a></p>";

        var badgeColor = !isProcessed ? "#111827" : (isSuccess ? "#047857" : "#b91c1c");
        var html = $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <meta name="robots" content="noindex,nofollow" />
  <title>{{encHeading}} - {{encStore}}</title>
</head>
<body style="font-family:system-ui,-apple-system,sans-serif;background:#f9fafb;color:#111827;margin:0;padding:40px 16px;">
  <main style="max-width:480px;margin:0 auto;background:#fff;border:1px solid #e5e7eb;border-radius:12px;padding:32px;box-shadow:0 1px 3px rgba(0,0,0,0.06);">
    <p style="margin:0 0 8px;font-size:13px;color:#6b7280;text-transform:uppercase;letter-spacing:0.05em;">{{encStore}}</p>
    <h1 style="margin:0 0 12px;font-size:22px;color:{{badgeColor}};">{{encHeading}}</h1>
    <p style="margin:0;line-height:1.6;color:#374151;">{{encMessage}}</p>
    {{actionHtml}}
  </main>
</body>
</html>
""";
        return Content(html, "text/html; charset=utf-8");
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
