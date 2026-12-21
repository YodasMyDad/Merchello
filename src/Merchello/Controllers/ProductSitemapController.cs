using System.Globalization;
using System.Text;
using Merchello.Core;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Public XML sitemap endpoints for virtual Merchello product URLs (<c>/sitemap-products.xml</c>
/// and multi-store prefixed equivalents), supporting 50,000-URL sitemap index pagination,
/// <c>hreflang</c> alternates, <c>HEAD</c>, and <c>ETag</c> / <c>If-Modified-Since</c> / <c>304 Not Modified</c> caching.
/// </summary>
[ApiController]
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
public class ProductSitemapController(
    IProductSitemapService sitemapService,
    IRateLimiter? rateLimiter = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : ControllerBase
{
    private const int MaxSitemapRequestsPerMinute = 120;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    [HttpGet("sitemap-products.xml")]
    [HttpHead("sitemap-products.xml")]
    [Produces("application/xml")]
    public Task<IActionResult> GetProductSitemap(CancellationToken ct) =>
        ServeSitemapAsync(routeStorePrefix: null, page: null, ct);

    [HttpGet("{storePrefix}/sitemap-products.xml")]
    [HttpHead("{storePrefix}/sitemap-products.xml")]
    [Produces("application/xml")]
    public Task<IActionResult> GetStorePrefixedProductSitemap(string storePrefix, CancellationToken ct) =>
        ServeSitemapAsync(routeStorePrefix: "/" + storePrefix.Trim('/'), page: null, ct);

    [HttpGet("{storePrefix1}/{storePrefix2}/sitemap-products.xml")]
    [HttpHead("{storePrefix1}/{storePrefix2}/sitemap-products.xml")]
    [Produces("application/xml")]
    public Task<IActionResult> GetTwoSegmentStorePrefixedProductSitemap(
        string storePrefix1,
        string storePrefix2,
        CancellationToken ct) =>
        ServeSitemapAsync(routeStorePrefix: $"/{storePrefix1.Trim('/')}/{storePrefix2.Trim('/')}", page: null, ct);

    [HttpGet("sitemap-products-{page:int}.xml")]
    [HttpHead("sitemap-products-{page:int}.xml")]
    [Produces("application/xml")]
    public Task<IActionResult> GetProductSitemapPage(int page, CancellationToken ct) =>
        ServeSitemapAsync(routeStorePrefix: null, page: page, ct);

    [HttpGet("{storePrefix}/sitemap-products-{page:int}.xml")]
    [HttpHead("{storePrefix}/sitemap-products-{page:int}.xml")]
    [Produces("application/xml")]
    public Task<IActionResult> GetStorePrefixedProductSitemapPage(string storePrefix, int page, CancellationToken ct) =>
        ServeSitemapAsync(routeStorePrefix: "/" + storePrefix.Trim('/'), page: page, ct);

    [HttpGet("{storePrefix1}/{storePrefix2}/sitemap-products-{page:int}.xml")]
    [HttpHead("{storePrefix1}/{storePrefix2}/sitemap-products-{page:int}.xml")]
    [Produces("application/xml")]
    public Task<IActionResult> GetTwoSegmentStorePrefixedProductSitemapPage(
        string storePrefix1,
        string storePrefix2,
        int page,
        CancellationToken ct) =>
        ServeSitemapAsync(routeStorePrefix: $"/{storePrefix1.Trim('/')}/{storePrefix2.Trim('/')}", page: page, ct);

    private async Task<IActionResult> ServeSitemapAsync(
        string? routeStorePrefix,
        int? page,
        CancellationToken ct)
    {
        if (!TryAcquireRateLimit(out var retryAfter))
        {
            return RateLimited(retryAfter);
        }

        // Defense-in-depth against CDN web cache poisoning via unkeyed X-Merchello-Store / ?storeId=:
        // public sitemap routes MUST resolve their store solely from Request.Host + URL path prefix,
        // never from an attacker-controlled header or query token.
        var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        var normalizedRoutePrefix = StoreRoutingHelper.NormalizePathPrefix(routeStorePrefix);
        IDisposable? hostResolvedStoreScope = null;
        try
        {
            var hasUntrustedStoreOverride = Request != null &&
                (Request.Headers.ContainsKey(Constants.MultiStore.StoreHeaderName) ||
                 Request.Query.ContainsKey(Constants.MultiStore.StoreQueryParam));

            if (hasUntrustedStoreOverride &&
                storeContext != null &&
                multiStoreService != null &&
                Request != null &&
                Request.Host.HasValue)
            {
                var requestPath = Request.Path.HasValue ? Request.Path.Value : null;
                var (hostStore, isMultiStoreActive) = await multiStoreService.ResolveStoreAsync(
                    explicitStoreToken: null,
                    umbracoRootKey: null,
                    host: Request.Host.Value,
                    path: requestPath,
                    ct: ct);
                if (hostStore != null)
                {
                    hostResolvedStoreScope = storeContext.BeginScope(
                        hostStore.Id,
                        hostStore.StoreKey,
                        hostStore.IsDefault,
                        isMultiStoreActive);
                    stashedPrefix = StoreRoutingHelper.ResolveStorePathPrefixForRequest(
                        hostStore,
                        Request.Host.Value,
                        requestPath);
                }
            }

            // Prevent duplicate crawl traps and cross-store root bypasses when a request hits
            // "/unknown-prefix/sitemap-products.xml" OR hits root "/sitemap-products.xml" when
            // the active store is bound to a non-empty path prefix.
            var effectivePrefix = stashedPrefix;
            if (!string.IsNullOrEmpty(normalizedRoutePrefix))
            {
                if (!string.Equals(normalizedRoutePrefix, stashedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var matchedConfiguredSubfolder = false;
                    if (string.IsNullOrEmpty(stashedPrefix) && storeSettingsService != null)
                    {
                        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                        var normalizedWebsite = StoreUrlHelper.NormalizeStoreBaseUrl(runtimeSettings.Merchello.Store.WebsiteUrl);
                        var configuredSubfolder = StoreUrlHelper.ExtractPathPrefix(normalizedWebsite);
                        if (!string.IsNullOrEmpty(configuredSubfolder) &&
                            string.Equals(normalizedRoutePrefix, configuredSubfolder, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedConfiguredSubfolder = true;
                            effectivePrefix = configuredSubfolder;
                        }
                    }

                    if (!matchedConfiguredSubfolder)
                    {
                        return NotFound();
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(stashedPrefix))
                {
                    return NotFound();
                }

                if (storeContext is { IsAllStoresScope: false } &&
                    storeContext.CurrentStoreId != Guid.Empty &&
                    multiStoreService != null)
                {
                    var activeStore = await multiStoreService.GetStoreByIdAsync(storeContext.CurrentStoreId, ct);
                    if (activeStore?.Domains is { Count: > 0 } &&
                        activeStore.Domains.All(d => !string.IsNullOrWhiteSpace(StoreRoutingHelper.NormalizePathPrefix(d.PathPrefix))))
                    {
                        return NotFound();
                    }
                }
            }

            var requestBaseUrl = Request != null && Request.Host.HasValue
                ? $"{Request.Scheme}://{Request.Host}{effectivePrefix}"
                : null;

            var result = await sitemapService.GetSitemapAsync(
                new GetProductSitemapParameters
                {
                    Page = page,
                    RequestBaseUrl = requestBaseUrl
                },
                ct);

            if (result == null)
            {
                return NotFound();
            }

            if (Response != null)
            {
                Response.Headers.CacheControl = result.IsTrustedOrigin
                    ? "public, max-age=300"
                    : "private, no-store";
                Response.Headers.ETag = result.ETag;
                Response.Headers.LastModified = result.LastModifiedUtc.ToString("R", CultureInfo.InvariantCulture);
            }

            if (Request != null)
            {
                if (Request.Headers.TryGetValue("If-None-Match", out var ifNoneMatch) &&
                    ifNoneMatch.Count > 0)
                {
                    if (ifNoneMatch.Any(v => MatchesETag(v, result.ETag)))
                    {
                        return StatusCode(StatusCodes.Status304NotModified);
                    }
                }
                else if (Request.Headers.TryGetValue("If-Modified-Since", out var ifModifiedSinceHeader) &&
                         DateTimeOffset.TryParse(
                             ifModifiedSinceHeader.ToString(),
                             CultureInfo.InvariantCulture,
                             DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                             out var ifModifiedSince))
                {
                    var lastModifiedTruncated = new DateTimeOffset(
                        result.LastModifiedUtc.Ticks - (result.LastModifiedUtc.Ticks % TimeSpan.TicksPerSecond),
                        TimeSpan.Zero);
                    if (lastModifiedTruncated <= ifModifiedSince)
                    {
                        return StatusCode(StatusCodes.Status304NotModified);
                    }
                }

                if (HttpMethods.IsHead(Request.Method))
                {
                    if (Response != null)
                    {
                        Response.ContentType = "application/xml; charset=utf-8";
                        Response.ContentLength = Encoding.UTF8.GetByteCount(result.Xml);
                    }

                    return new EmptyResult();
                }
            }

            return Content(result.Xml, "application/xml; charset=utf-8");
        }
        finally
        {
            hostResolvedStoreScope?.Dispose();
        }
    }

    private bool TryAcquireRateLimit(out TimeSpan? retryAfter)
    {
        retryAfter = null;
        if (rateLimiter == null)
        {
            return true;
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var decision = rateLimiter.TryAcquire($"product-sitemap:{clientIp}", MaxSitemapRequestsPerMinute, RateLimitWindow);
        retryAfter = decision.RetryAfter;
        return decision.IsAllowed;
    }

    private ContentResult RateLimited(TimeSpan? retryAfter)
    {
        var retrySeconds = Math.Max(1, (int)Math.Ceiling((retryAfter ?? RateLimitWindow).TotalSeconds));
        if (Response != null)
        {
            Response.Headers.RetryAfter = retrySeconds.ToString(CultureInfo.InvariantCulture);
        }

        return new ContentResult
        {
            StatusCode = StatusCodes.Status429TooManyRequests,
            ContentType = "text/plain; charset=utf-8",
            Content = "Too many sitemap requests. Please try again shortly."
        };
    }

    private static bool MatchesETag(string? ifNoneMatchHeader, string currentETag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatchHeader))
        {
            return false;
        }

        foreach (var rawTag in ifNoneMatchHeader.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawTag.Trim();
            if (trimmed == "*" ||
                string.Equals(trimmed, currentETag, StringComparison.Ordinal) ||
                string.Equals(trimmed, "W/" + currentETag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
