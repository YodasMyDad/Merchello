using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;

namespace Merchello.Middleware;

/// <summary>
/// Captures marketing attribution parameters (UTM tags, ad click IDs, external referrer, and landing page)
/// on GET storefront page requests into a signed, store-scoped cookie without redirecting or interfering
/// with client-side analytics scripts.
/// </summary>
public class OrderAttributionMiddleware(
    RequestDelegate next,
    ILogger<OrderAttributionMiddleware> logger,
    IRuntimeState? runtimeState = null)
{
    private static readonly PathString[] ExcludedPaths =
    [
        "/umbraco",
        "/api",
        "/App_Plugins",
        "/media",
        "/merchello",
        "/.well-known",
        "/css",
        "/js",
        "/lib",
        "/images"
    ];

    private static readonly PathString[] ExcludedStoreRelativePaths =
    [
        "/checkout",
        "/account",
        "/reviews",
        "/waitlist",
        "/marketing"
    ];

    private static readonly HashSet<string> StaticFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".css", ".map",
        ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp", ".avif", ".ico",
        ".woff", ".woff2", ".ttf", ".eot", ".otf",
        ".json", ".xml", ".txt", ".pdf", ".gz", ".zip", ".mp4", ".webm"
    };

    public async Task InvokeAsync(HttpContext context)
    {
        if (runtimeState is not null && runtimeState.Level != RuntimeLevel.Run)
        {
            await next(context);
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method) &&
            !ShouldSkipRequest(context.Request))
        {
            try
            {
                var attributionService = context.RequestServices?.GetService<IOrderAttributionService>();
                attributionService?.CaptureFromHttpContext();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error in order attribution middleware; continuing request pipeline.");
            }
        }

        await next(context);
    }

    internal static bool ShouldSkipRequest(HttpRequest request)
    {
        var path = request.Path.Value;
        if (!string.IsNullOrEmpty(path))
        {
            if (IsUnderAny(path, ExcludedPaths) || StaticFileRequest.IsStaticFile(request.HttpContext))
            {
                return true;
            }

            // Strip active multi-store path prefix so store-prefixed checkout/token/account routes
            // (e.g. /uk/checkout/order-status/{token}, /uk/account/activate) never leak tokens or
            // let payment-gateway redirects overwrite referrer analytics.
            var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(request.HttpContext);
            var unprefixed = StoreRoutingHelper.StripPathPrefix(path, stashedPrefix);
            var normalizedStorePath = string.IsNullOrEmpty(unprefixed)
                ? "/"
                : (unprefixed[0] == '/' ? unprefixed : "/" + unprefixed);
            if (IsUnderAny(normalizedStorePath, ExcludedStoreRelativePaths))
            {
                return true;
            }

            var extension = Path.GetExtension(path);
            if (extension.Equals(".xml", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(path).StartsWith("sitemap-products", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Without a route that matched, the file name is all there is to go by
            if (request.HttpContext.GetEndpoint() == null && StaticFileExtensions.Contains(extension))
            {
                return true;
            }
        }

        // Skip non-document browser subresource / fetch / prefetch requests when Sec-Fetch-Dest is supplied.
        var fetchDest = request.Headers["Sec-Fetch-Dest"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(fetchDest) &&
            !string.Equals(fetchDest, "document", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fetchDest, "iframe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Compares whole path segments, so a page such as /media-stand is not taken for /media.
    /// </summary>
    private static bool IsUnderAny(string path, PathString[] parents) =>
        parents.Any(parent => new PathString(path).StartsWithSegments(parent, StringComparison.OrdinalIgnoreCase));
}
