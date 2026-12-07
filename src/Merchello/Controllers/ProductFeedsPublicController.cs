using System.IO.Compression;
using Merchello.Core;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;

namespace Merchello.Controllers;

[ApiController]
[Route("api/merchello/feeds")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class ProductFeedsPublicController(
    IProductFeedService productFeedService) : ControllerBase
{
    [HttpGet("{slug}.xml")]
    [Produces("application/xml")]
    public async Task<IActionResult> GetProductsFeed(string slug, CancellationToken ct)
    {
        var file = await productFeedService.GetFeedFileAsync(slug, Constants.ProductFeedFormats.Xml, ct);
        if (file?.FilePath != null && System.IO.File.Exists(file.FilePath))
        {
            return PhysicalFile(file.FilePath, file.ContentType);
        }

        var xml = await productFeedService.GetProductsXmlAsync(slug, ct);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return NotFound();
        }

        return Content(xml, "application/xml; charset=utf-8");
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

        Response.Headers.ContentDisposition = $"attachment; filename=\"{file.FileName}.gz\"";
        Response.ContentType = "application/gzip";

        await using var source = new FileStream(file.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536, useAsync: true);
        await using var gzip = new GZipStream(Response.Body, CompressionLevel.Optimal, leaveOpen: true);
        await source.CopyToAsync(gzip, ct);
        await gzip.FlushAsync(ct);

        return new EmptyResult();
    }

    [HttpGet("{slug}/promotions.xml")]
    [Produces("application/xml")]
    public async Task<IActionResult> GetPromotionsFeed(string slug, CancellationToken ct)
    {
        var filePath = await productFeedService.GetPromotionsXmlFilePathAsync(slug, ct);
        if (!string.IsNullOrWhiteSpace(filePath) && System.IO.File.Exists(filePath))
        {
            return PhysicalFile(filePath, "application/xml; charset=utf-8");
        }

        var xml = await productFeedService.GetPromotionsXmlAsync(slug, ct);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return NotFound();
        }

        return Content(xml, "application/xml; charset=utf-8");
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
        var file = await productFeedService.GetFeedFileAsync(slug, format, ct);
        if (file?.FilePath != null && System.IO.File.Exists(file.FilePath))
        {
            return PhysicalFile(file.FilePath, file.ContentType);
        }

        return NotFound();
    }
}
