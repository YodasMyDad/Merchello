using System.Globalization;
using System.Text;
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
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
public class ProductSitemapController(
    IProductSitemapService sitemapService,
    IRateLimiter? rateLimiter = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ControllerBase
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

        // Prevent duplicate crawl traps when a request hits "/unknown-prefix/sitemap-products.xml"
        // that does not match the active store's configured path prefix (or single-store WebsiteUrl subfolder prefix).
        var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        var normalizedRoutePrefix = StoreRoutingHelper.NormalizePathPrefix(routeStorePrefix);
        var effectivePrefix = stashedPrefix;
        if (!string.IsNullOrEmpty(normalizedRoutePrefix) &&
            !string.Equals(normalizedRoutePrefix, stashedPrefix, StringComparison.OrdinalIgnoreCase))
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
            Response.Headers.CacheControl = "public, max-age=300";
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
