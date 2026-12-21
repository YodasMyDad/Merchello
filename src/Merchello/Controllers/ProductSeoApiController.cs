using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Seo.Dtos;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API endpoints for Product SEO: URL change history flags, explicit 301/302 redirect CRUD,
/// CSV import/export, and virtual product XML sitemap coverage metrics.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ProductSeoApiController(
    IUrlRedirectService urlRedirectService,
    IProductSitemapService sitemapService,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null) : MerchelloApiControllerBase
{
    private const long MaxCsvUploadBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Gets virtual product XML sitemap URL and coverage metrics for the active store.
    /// </summary>
    [HttpGet("products/seo/sitemap-summary")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductSitemapSummaryDto>(StatusCodes.Status200OK)]
    public async Task<ProductSitemapSummaryDto> GetSitemapSummary(CancellationToken ct)
    {
        var requestBaseUrl = Request != null && Request.Host.HasValue
            ? $"{Request.Scheme}://{Request.Host}"
            : null;
        return await sitemapService.GetSitemapSummaryAsync(requestBaseUrl, ct);
    }

    /// <summary>
    /// Gets URL/slug change history for a specific product root.
    /// </summary>
    [HttpGet("products/{productRootId:guid}/url-history")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ProductUrlHistoryItemDto>>(StatusCodes.Status200OK)]
    public async Task<List<ProductUrlHistoryItemDto>> GetProductUrlHistory(
        Guid productRootId,
        [FromQuery] ProductUrlChangeResolution? resolution = null,
        CancellationToken ct = default)
    {
        return await urlRedirectService.GetProductUrlHistoryAsync(
            new GetProductUrlHistoryParameters
            {
                ProductRootId = productRootId,
                Resolution = resolution
            },
            ct);
    }

    /// <summary>
    /// Queries URL/slug change history across all products accessible to the active store.
    /// </summary>
    [HttpGet("products/url-history")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductUrlHistoryPageDto>(StatusCodes.Status200OK)]
    public async Task<ProductUrlHistoryPageDto> QueryUrlHistory(
        [FromQuery] ProductUrlChangeResolution? resolution = null,
        [FromQuery] Guid? productRootId = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        return await urlRedirectService.QueryUrlHistoryAsync(
            new GetPendingUrlChangesParameters
            {
                Resolution = resolution,
                ProductRootId = productRootId,
                Search = search,
                Page = page,
                PageSize = pageSize
            },
            ct);
    }

    /// <summary>
    /// Exports product URL change history as a formula-safe UTF-8 BOM CSV file.
    /// </summary>
    [HttpGet("products/url-history/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [Produces("text/csv")]
    public async Task<IActionResult> ExportUrlHistoryCsv(
        [FromQuery] ProductUrlChangeResolution? resolution = null,
        [FromQuery] Guid? productRootId = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var bytes = await urlRedirectService.ExportUrlHistoryCsvAsync(
            new ExportUrlRedirectsCsvParameters
            {
                HistoryResolution = resolution,
                ProductRootId = productRootId,
                Search = search
            },
            ct);

        return File(bytes, "text/csv; charset=utf-8", "product-url-changes.csv");
    }

    /// <summary>
    /// Dismisses a single pending URL change flag without creating any redirect.
    /// </summary>
    [HttpPost("products/url-history/{historyId:guid}/dismiss")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DismissUrlChange(Guid historyId, CancellationToken ct)
    {
        var result = await urlRedirectService.DismissProductUrlChangeAsync(
            new DismissProductUrlChangeParameters
            {
                HistoryId = historyId,
                ResolvedBy = ResolveActorName()
            },
            ct);

        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(new { dismissedCount = result.ResultObject });
    }

    /// <summary>
    /// Dismisses all pending URL change flags for a product root without creating any redirects.
    /// </summary>
    [HttpPost("products/{productRootId:guid}/url-history/dismiss-all")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DismissAllUrlChangesForProduct(Guid productRootId, CancellationToken ct)
    {
        var result = await urlRedirectService.DismissProductUrlChangeAsync(
            new DismissProductUrlChangeParameters
            {
                ProductRootId = productRootId,
                ResolvedBy = ResolveActorName()
            },
            ct);

        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(new { dismissedCount = result.ResultObject });
    }

    /// <summary>
    /// Explicitly activates a 301 or 302 redirect from a recorded product URL change history entry.
    /// </summary>
    [HttpPost("products/url-history/{historyId:guid}/activate-redirect")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<UrlRedirectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ActivateRedirectFromHistory(
        Guid historyId,
        [FromBody] ActivateRedirectFromHistoryDto? request,
        CancellationToken ct)
    {
        var result = await urlRedirectService.ActivateRedirectFromHistoryAsync(
            new ActivateRedirectFromHistoryParameters
            {
                HistoryId = historyId,
                StatusCode = request?.StatusCode ?? 301,
                TargetPathOverride = request?.TargetPath,
                ActorName = ResolveActorName()
            },
            ct);

        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Lists active product/manual URL redirects for the active store.
    /// </summary>
    [HttpGet("products/redirects")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<UrlRedirectPageDto>(StatusCodes.Status200OK)]
    public async Task<UrlRedirectPageDto> QueryRedirects(
        [FromQuery] string? search = null,
        [FromQuery] Guid? productRootId = null,
        [FromQuery] string? culture = null,
        [FromQuery] int? statusCode = null,
        [FromQuery] bool? isFromHistory = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        return await urlRedirectService.QueryRedirectsAsync(
            new UrlRedirectQueryParameters
            {
                Search = search,
                ProductRootId = productRootId,
                Culture = culture,
                StatusCode = statusCode,
                IsFromHistory = isFromHistory,
                Page = page,
                PageSize = pageSize
            },
            ct);
    }

    /// <summary>
    /// Gets a single redirect rule by ID (store-scoped).
    /// </summary>
    [HttpGet("products/redirects/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<UrlRedirectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRedirect(Guid id, CancellationToken ct)
    {
        var dto = await urlRedirectService.GetRedirectByIdAsync(id, ct);
        return dto == null ? NotFound() : Ok(dto);
    }

    /// <summary>
    /// Creates a manual URL redirect rule for the active store.
    /// </summary>
    [HttpPost("products/redirects")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<UrlRedirectDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateRedirect([FromBody] CreateUrlRedirectDto request, CancellationToken ct)
    {
        var result = await urlRedirectService.CreateRedirectAsync(
            new CreateUrlRedirectParameters
            {
                SourcePath = request.SourcePath,
                TargetPath = request.TargetPath,
                StatusCode = request.StatusCode,
                Culture = request.Culture,
                ProductRootId = request.ProductRootId,
                IsFromHistory = false,
                CreatedBy = ResolveActorName()
            },
            ct);

        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return CreatedAtAction(nameof(GetRedirect), new { id = result.ResultObject!.Id }, result.ResultObject);
    }

    /// <summary>
    /// Updates an existing URL redirect rule.
    /// </summary>
    [HttpPut("products/redirects/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<UrlRedirectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateRedirect(Guid id, [FromBody] UpdateUrlRedirectDto request, CancellationToken ct)
    {
        var result = await urlRedirectService.UpdateRedirectAsync(
            new UpdateUrlRedirectParameters
            {
                Id = id,
                SourcePath = request.SourcePath,
                TargetPath = request.TargetPath,
                StatusCode = request.StatusCode,
                Culture = request.Culture,
                ProductRootId = request.ProductRootId
            },
            ct);

        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Deletes a URL redirect rule.
    /// </summary>
    [HttpDelete("products/redirects/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteRedirect(Guid id, CancellationToken ct)
    {
        var result = await urlRedirectService.DeleteRedirectAsync(id, ct);
        if (CrudError(result) is { } error)
        {
            return error;
        }

        return NoContent();
    }

    /// <summary>
    /// Exports active store-scoped redirects as a formula-safe UTF-8 BOM CSV file.
    /// </summary>
    [HttpGet("products/redirects/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [Produces("text/csv")]
    public async Task<IActionResult> ExportRedirectsCsv(
        [FromQuery] string? search = null,
        [FromQuery] Guid? productRootId = null,
        [FromQuery] string? culture = null,
        [FromQuery] int? statusCode = null,
        [FromQuery] bool? isFromHistory = null,
        CancellationToken ct = default)
    {
        var bytes = await urlRedirectService.ExportRedirectsCsvAsync(
            new ExportUrlRedirectsCsvParameters
            {
                Search = search,
                ProductRootId = productRootId,
                Culture = culture,
                StatusCode = statusCode,
                IsFromHistory = isFromHistory
            },
            ct);

        return File(bytes, "text/csv; charset=utf-8", "product-url-redirects.csv");
    }

    /// <summary>
    /// Imports redirect rules from a CSV file (max 2 MB, columns: sourcePath, targetPath, statusCode, culture).
    /// </summary>
    [HttpPost("products/redirects/import")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [RequestSizeLimit(MaxCsvUploadBytes + 64 * 1024)]
    [ProducesResponseType<UrlRedirectCsvImportResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ImportRedirectsCsv(
        IFormFile? file,
        [FromQuery] bool overwriteExisting = false,
        CancellationToken ct = default)
    {
        if (file == null || file.Length == 0)
        {
            return BadRequest("Please select a non-empty CSV file to import.");
        }

        if (file.Length > MaxCsvUploadBytes)
        {
            return BadRequest("CSV file exceeds the 2 MB maximum upload size.");
        }

        await using var stream = file.OpenReadStream();
        var result = await urlRedirectService.ImportRedirectsCsvAsync(
            new ImportUrlRedirectsCsvParameters
            {
                CsvStream = stream,
                OverwriteExisting = overwriteExisting,
                ActorName = ResolveActorName()
            },
            ct);

        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    private string? ResolveActorName() =>
        backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser?.Name
        ?? User?.Identity?.Name;
}
