using Merchello.Core;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Web;

namespace Merchello.Controllers;

/// <summary>
/// Handles shareable storefront discount links (<c>/discount/{code}</c> and store-prefixed variants),
/// persisting a signed store-scoped pending discount cookie, immediately applying to any existing
/// non-empty basket, and redirecting to a validated local path.
/// </summary>
public class DiscountLinkController(
    IPendingDiscountCodeService pendingDiscountCodeService,
    ICheckoutService checkoutService,
    IRateLimiter rateLimiter,
    ILogger<DiscountLinkController> logger,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : Controller
{
    private const int MaxRequestsPerMinute = 30;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    [HttpGet("discount/{code}")]
    [HttpGet("{storePrefix}/discount/{code}")]
    [HttpGet("{storePrefix1}/{storePrefix2}/discount/{code}")]
    public async Task<IActionResult> ApplyAndRedirect(
        string code,
        [FromQuery] string? redirect = null,
        [FromQuery] string? returnUrl = null,
        [FromRoute] string? storePrefix = null,
        [FromRoute] string? storePrefix1 = null,
        [FromRoute] string? storePrefix2 = null,
        CancellationToken ct = default)
    {
        // Prevent arbitrary 1- or 2-segment URLs (e.g. /blog/discount/black-friday) from hijacking Umbraco CMS pages.
        var routePrefix = ResolveRoutePrefix(storePrefix, storePrefix1, storePrefix2);
        var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        if (!string.IsNullOrEmpty(routePrefix) &&
            !string.Equals(routePrefix, stashedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";

        var destination = ResolveSafeRedirectTarget(redirect ?? returnUrl);

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimit = rateLimiter.TryAcquire($"discount-link:{clientIp}", MaxRequestsPerMinute, RateLimitWindow);
        if (!rateLimit.IsAllowed)
        {
            logger.LogWarning("Discount link rate limit exceeded for IP {ClientIp}.", clientIp);
            return Redirect(destination);
        }

        if (pendingDiscountCodeService.SetPendingCode(code))
        {
            try
            {
                var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
                if (basket != null)
                {
                    await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                        basket,
                        basket.ShippingAddress?.CountryCode,
                        ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Immediate discount link application failed; pending code remains saved for checkout.");
            }
        }

        return Redirect(destination);
    }

    internal string ResolveSafeRedirectTarget(string? candidate)
    {
        var fallback = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return fallback;
        }

        var trimmed = candidate.Trim();
        if (!IsSafeLocalRedirectPath(trimmed))
        {
            return fallback;
        }

        // Prevent open-loop redirects back to /discount/*
        var pathPart = trimmed.Split(['?', '#'], 2)[0];
        var prefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        var unprefixed = StoreRoutingHelper.StripPathPrefix(pathPart.Trim('/'), prefix);
        if (unprefixed.Equals("discount", StringComparison.OrdinalIgnoreCase) ||
            unprefixed.StartsWith("discount/", StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        // Preserve active store prefix without double-prefixing
        if (!string.IsNullOrEmpty(prefix) &&
            !StoreRoutingHelper.MatchesPathPrefix(pathPart, prefix))
        {
            return $"{prefix}{trimmed}";
        }

        return trimmed;
    }

    internal static bool IsSafeLocalRedirectPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path[0] != '/')
        {
            return false;
        }

        // Reject protocol-relative (//evil.com), backslash (/\evil.com), embedded backslashes, schemes, and control chars
        if (path.Length > 1 && (path[1] == '/' || path[1] == '\\'))
        {
            return false;
        }

        if (path.Contains('\\') ||
            path.Contains("://", StringComparison.Ordinal) ||
            path.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            return false;
        }

        // Ensure query-less path does not contain control characters
        foreach (var ch in path)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        return Uri.TryCreate(path, UriKind.Relative, out _);
    }

    private static string ResolveRoutePrefix(string? storePrefix, string? storePrefix1, string? storePrefix2)
    {
        var raw = !string.IsNullOrEmpty(storePrefix1) && !string.IsNullOrEmpty(storePrefix2)
            ? $"/{storePrefix1}/{storePrefix2}"
            : !string.IsNullOrEmpty(storePrefix)
                ? $"/{storePrefix}"
                : string.Empty;

        return StoreRoutingHelper.NormalizePathPrefix(raw);
    }
}
