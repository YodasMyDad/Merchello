using Merchello.Controllers;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;

namespace Merchello.Middleware;

/// <summary>
/// Intercepts <c>?discount=CODE</c> query parameters on GET storefront requests, stores the code in a
/// signed store-scoped pending discount cookie, applies it immediately if a basket exists, and redirects
/// to the same safe local URL with the <c>discount</c> query parameter removed.
/// </summary>
public class DiscountLinkMiddleware(
    RequestDelegate next,
    ILogger<DiscountLinkMiddleware> logger,
    IRuntimeState? runtimeState = null,
    IRateLimiter? rateLimiter = null)
{
    private const string DiscountQueryParam = "discount";
    private const int MaxRequestsPerMinute = 30;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    // Compared by whole segment, so a page such as /merchello-mugs is not one of them.
    private static readonly PathString[] ExcludedSegments = ["/umbraco", "/api", "/merchello", "/.well-known"];

    public async Task InvokeAsync(HttpContext context)
    {
        if (runtimeState is not null && runtimeState.Level != RuntimeLevel.Run)
        {
            await next(context);
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method) ||
            !context.Request.Query.TryGetValue(DiscountQueryParam, out var discountValues))
        {
            await next(context);
            return;
        }

        var rawCode = discountValues.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (string.IsNullOrWhiteSpace(rawCode) || StaticFileRequest.IsStaticFile(context) || ShouldSkipPath(context.Request.Path))
        {
            await next(context);
            return;
        }

        var pendingService = context.RequestServices?.GetService<IPendingDiscountCodeService>();
        if (pendingService == null)
        {
            await next(context);
            return;
        }

        // The page itself runs outside the try block, so that an error in it is not caught here and the page does not run twice.
        try
        {
            var isAllowed = true;
            var effectiveRateLimiter = rateLimiter ?? context.RequestServices?.GetService<IRateLimiter>();
            if (effectiveRateLimiter != null)
            {
                var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var limit = effectiveRateLimiter.TryAcquire(
                    $"discount-link:{clientIp}",
                    MaxRequestsPerMinute,
                    RateLimitWindow);
                isAllowed = limit.IsAllowed;
                if (!isAllowed)
                {
                    logger.LogWarning("Query discount link rate limit exceeded for IP {ClientIp}.", clientIp);
                }
            }

            if (isAllowed && pendingService.SetPendingCode(rawCode))
            {
                var checkoutService = context.RequestServices?.GetService<ICheckoutService>();
                if (checkoutService != null)
                {
                    var basket = await checkoutService.GetBasket(new GetBasketParameters(), context.RequestAborted);
                    if (basket != null)
                    {
                        await pendingService.TryApplyPendingCodeToBasketAsync(
                            basket,
                            basket.ShippingAddress?.CountryCode,
                            context.RequestAborted);
                    }
                }

                context.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
                context.Response.Headers["Pragma"] = "no-cache";
                context.Response.Headers["Expires"] = "0";

                var cleanUrl = BuildUrlWithoutDiscountParam(context.Request);
                context.Response.Redirect(cleanUrl, permanent: false);
                return;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error in discount link middleware; continuing request pipeline.");
        }

        await next(context);
    }

    private static bool ShouldSkipPath(PathString requestPath)
    {
        if (requestPath.Value is not { Length: > 0 } path)
        {
            return false;
        }

        foreach (var segment in ExcludedSegments)
        {
            if (requestPath.StartsWithSegments(segment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Product sitemaps, also those of a store below a path prefix.
        if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
            path.LastIndexOf('/') == path.LastIndexOf("/sitemap-products", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Dedicated /discount/{code} route handles its own redirect.
        var trimmed = path.Trim('/');
        return trimmed.StartsWith("discount/", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("/discount/", StringComparison.OrdinalIgnoreCase);
    }

    internal static string BuildUrlWithoutDiscountParam(HttpRequest request)
    {
        var rawPath = $"{request.PathBase.Value}{request.Path.Value}";
        var safePath = DiscountLinkController.IsSafeLocalRedirectPath(rawPath) ? rawPath : "/";

        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var (key, values) in request.Query)
        {
            if (string.Equals(key, DiscountQueryParam, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in values)
            {
                pairs.Add(new KeyValuePair<string, string?>(key, value));
            }
        }

        var queryString = pairs.Count > 0
            ? QueryString.Create(pairs).Value ?? string.Empty
            : string.Empty;

        return $"{safePath}{queryString}";
    }
}
