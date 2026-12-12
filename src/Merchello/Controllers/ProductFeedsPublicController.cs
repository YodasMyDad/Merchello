using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using Merchello.Core;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;

namespace Merchello.Controllers;

[ApiController]
[Route("api/merchello/feeds")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class ProductFeedsPublicController(
    IProductFeedService productFeedService,
    IRateLimiter? rateLimiter = null) : ControllerBase
{
    private const int MaxFeedRequestsPerMinute = 120;
    private static readonly TimeSpan FeedRateLimitWindow = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> GzipBuildLocks = new(StringComparer.OrdinalIgnoreCase);

    [HttpGet("{slug}.xml")]
    [Produces("application/xml")]
    public async Task<IActionResult> GetProductsFeed(string slug, CancellationToken ct)
    {
        if (!TryAcquireFeedRateLimit(out var retryAfter))
        {
            return FeedRateLimited(retryAfter);
        }

        var file = await productFeedService.GetFeedFileAsync(slug, Constants.ProductFeedFormats.Xml, ct);
        if (file?.FilePath != null && System.IO.File.Exists(file.FilePath))
        {
            return PhysicalFile(file.FilePath, file.ContentType);
        }

        return NotFound();
    }

    [HttpGet("{slug}.jsonl")]
    [Produces("application/x-ndjson")]
    public Task<IActionResult> GetProductsFeedJsonl(string slug, CancellationToken ct) =>
        ServeFormattedFeedAsync(slug, Constants.ProductFeedFormats.Jsonl, ct);

    [HttpGet("{slug}.json")]
    [Produces("application/json")]
    public Task<IActionResult> GetProductsFeedJson(string slug, CancellationToken ct) =>
        ServeFormattedFeedAsync(slug, Constants.ProductFeedFormats.Json, ct);

    [HttpGet("{slug}.csv")]
    [Produces("text/csv")]
    public Task<IActionResult> GetProductsFeedCsv(string slug, CancellationToken ct) =>
        ServeFormattedFeedAsync(slug, Constants.ProductFeedFormats.Csv, ct);

    [HttpGet("{slug}.tsv")]
    [Produces("text/tab-separated-values")]
    public Task<IActionResult> GetProductsFeedTsv(string slug, CancellationToken ct) =>
        ServeFormattedFeedAsync(slug, Constants.ProductFeedFormats.Tsv, ct);

    [HttpGet("{slug}.{format}.gz")]
    [Produces("application/gzip")]
    public async Task<IActionResult> GetProductsFeedGzip(string slug, string format, CancellationToken ct)
    {
        if (!TryAcquireFeedRateLimit(out var retryAfter))
        {
            return FeedRateLimited(retryAfter);
        }

        var normalizedFormat = format.Trim().ToLowerInvariant();
        if (normalizedFormat is not (
            Constants.ProductFeedFormats.Xml or
            Constants.ProductFeedFormats.Jsonl or
            Constants.ProductFeedFormats.Json or
            Constants.ProductFeedFormats.Csv or
            Constants.ProductFeedFormats.Tsv))
        {
            return NotFound();
        }

        var file = await productFeedService.GetFeedFileAsync(slug, normalizedFormat, ct);
        if (file?.FilePath == null || !System.IO.File.Exists(file.FilePath))
        {
            return NotFound();
        }

        var gzPath = await EnsureGzipArtifactAsync(file.FilePath, ct);
        if (gzPath == null || !System.IO.File.Exists(gzPath))
        {
            return NotFound();
        }

        return PhysicalFile(gzPath, "application/gzip", $"{file.FileName}.gz");
    }

    [HttpGet("{slug}/promotions.xml")]
    [Produces("application/xml")]
    public async Task<IActionResult> GetPromotionsFeed(string slug, CancellationToken ct)
    {
        if (!TryAcquireFeedRateLimit(out var retryAfter))
        {
            return FeedRateLimited(retryAfter);
        }

        var filePath = await productFeedService.GetPromotionsXmlFilePathAsync(slug, ct);
        if (!string.IsNullOrWhiteSpace(filePath) && System.IO.File.Exists(filePath))
        {
            return PhysicalFile(filePath, "application/xml; charset=utf-8");
        }

        return NotFound();
    }

    [HttpGet("auto-discount/active")]
    public IActionResult GetActiveAutoDiscount()
    {
        var discount = HttpContext.Items["MerchelloGoogleAutoDiscount"] as GoogleAutoDiscountActiveDto;
        if (discount == null)
        {
            return NoContent();
        }

        return Ok(discount);
    }

    private async Task<IActionResult> ServeFormattedFeedAsync(string slug, string format, CancellationToken ct)
    {
        if (!TryAcquireFeedRateLimit(out var retryAfter))
        {
            return FeedRateLimited(retryAfter);
        }

        var file = await productFeedService.GetFeedFileAsync(slug, format, ct);
        if (file?.FilePath != null && System.IO.File.Exists(file.FilePath))
        {
            return PhysicalFile(file.FilePath, file.ContentType);
        }

        return NotFound();
    }

    private bool TryAcquireFeedRateLimit(out TimeSpan? retryAfter)
    {
        retryAfter = null;
        if (rateLimiter == null)
        {
            return true;
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var result = rateLimiter.TryAcquire($"product-feeds-public:{clientIp}", MaxFeedRequestsPerMinute, FeedRateLimitWindow);
        retryAfter = result.RetryAfter;
        return result.IsAllowed;
    }

    /// <summary>
    /// Plain-text 429 with a <c>Retry-After</c> header. A <see cref="ContentResult"/> bypasses the actions'
    /// <c>[Produces("application/xml" | "text/csv" | ...)]</c> content negotiation, which would otherwise turn a string
    /// body into a 406 and leave crawlers without a retry signal.
    /// </summary>
    private ContentResult FeedRateLimited(TimeSpan? retryAfter)
    {
        var retrySeconds = Math.Max(1, (int)Math.Ceiling((retryAfter ?? FeedRateLimitWindow).TotalSeconds));
        if (Response != null)
        {
            Response.Headers.RetryAfter = retrySeconds.ToString(CultureInfo.InvariantCulture);
        }

        return new ContentResult
        {
            StatusCode = StatusCodes.Status429TooManyRequests,
            ContentType = "text/plain; charset=utf-8",
            Content = "Too many feed requests. Please try again shortly."
        };
    }

    private static async Task<string?> EnsureGzipArtifactAsync(string sourceFilePath, CancellationToken ct)
    {
        var gzPath = $"{sourceFilePath}.gz";
        if (IsFreshGzipArtifact(sourceFilePath, gzPath))
        {
            return gzPath;
        }

        var buildLock = GzipBuildLocks.GetOrAdd(gzPath, _ => new SemaphoreSlim(1, 1));
        await buildLock.WaitAsync(ct);
        try
        {
            if (IsFreshGzipArtifact(sourceFilePath, gzPath))
            {
                return gzPath;
            }

            if (!System.IO.File.Exists(sourceFilePath))
            {
                return null;
            }

            var tempGzPath = $"{gzPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var source = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536, useAsync: true))
                await using (var dest = new FileStream(tempGzPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true))
                await using (var gzip = new GZipStream(dest, CompressionLevel.Fastest, leaveOpen: false))
                {
                    await source.CopyToAsync(gzip, ct);
                }

                System.IO.File.Move(tempGzPath, gzPath, overwrite: true);
                return gzPath;
            }
            catch
            {
                try
                {
                    if (System.IO.File.Exists(tempGzPath))
                    {
                        System.IO.File.Delete(tempGzPath);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup
                }

                throw;
            }
        }
        finally
        {
            buildLock.Release();
        }
    }

    private static bool IsFreshGzipArtifact(string sourceFilePath, string gzPath)
    {
        if (!System.IO.File.Exists(gzPath) || !System.IO.File.Exists(sourceFilePath))
        {
            return false;
        }

        return System.IO.File.GetLastWriteTimeUtc(gzPath) >= System.IO.File.GetLastWriteTimeUtc(sourceFilePath);
    }
}
