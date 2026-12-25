using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Dtos;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Filters;
using Merchello.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Merchello.Controllers;

/// <summary>
/// API controller for secure digital product downloads.
/// Enforces Umbraco member authentication explicitly so headless/SPA clients receive 401 JSON
/// rather than an HTML login redirect. A browser that opens a download link gets a page of the shop instead.
/// </summary>
[ApiController]
[Route("api/merchello/downloads")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class DownloadsController(
    IDigitalProductService digitalProductService,
    IMediaService mediaService,
    ICustomerService customerService,
    IInvoiceService invoiceService,
    IMemberManager memberManager,
    IWebHostEnvironment? webHostEnvironment = null,
    IStoreContext? storeContext = null,
    MediaFileManager? mediaFileManager = null,
    ILogger<DownloadsController>? logger = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null) : ControllerBase
{
    /// <summary>
    /// Downloads a file using a secure token.
    /// Rate limited to prevent abuse. Requires an authenticated member who owns the download link.
    /// </summary>
    [HttpGet("{token}")]
    [EnableRateLimiting("downloads")]
    [TypeFilter(typeof(LinkStatusPageFilter), Arguments = [true])]
    public async Task<IActionResult> Download(string token, CancellationToken ct)
    {
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return Unauthorized(new { error = "Please sign in to access your downloads." });
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        if (customer == null || customer.IsAnonymized)
        {
            return Unauthorized(new { error = "Please sign in to access your downloads." });
        }

        var customerId = customer.Id;

        // Validate the token
        var validationResult = await digitalProductService.ValidateDownloadTokenAsync(
            new ValidateDownloadTokenParameters
            {
                Token = token,
                CustomerId = customerId
            }, ct);

        if (!validationResult.Success || validationResult.ResultObject == null)
        {
            var errorMessage = validationResult.Messages.FirstOrDefault()?.Message ?? "Invalid download token";

            if (errorMessage.Contains("limit reached", StringComparison.OrdinalIgnoreCase) ||
                errorMessage.Contains("revoked", StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = errorMessage });
            }

            if (errorMessage.Contains("invalid download token", StringComparison.OrdinalIgnoreCase) ||
                errorMessage.Contains("expired", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(new { error = errorMessage });
            }

            return BadRequest(new { error = errorMessage });
        }

        var link = validationResult.ResultObject;

        // Get the media file
        if (!Guid.TryParse(link.MediaId, out var mediaGuid))
        {
            return NotFound(new { error = "Media file not found" });
        }

        var media = mediaService.GetById(mediaGuid);
        if (media == null)
        {
            return NotFound(new { error = "Media file not found" });
        }

        // Get the file path from the media
        var umbracoFile = media.GetValue<string>("umbracoFile");
        if (string.IsNullOrEmpty(umbracoFile))
        {
            return NotFound(new { error = "Media file path not found" });
        }

        // Parse the src from umbracoFile (may be JSON or direct path)
        string filePath;
        if (umbracoFile.StartsWith('{'))
        {
            // JSON format: {"src":"/media/...","crops":[]}
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(umbracoFile);
                filePath = json.RootElement.TryGetProperty("src", out var srcProp)
                    ? srcProp.GetString() ?? ""
                    : "";
            }
            catch
            {
                // Expected: JSON parsing may fail for legacy/malformed data - fall back to treating as direct path
                filePath = umbracoFile;
            }
        }
        else
        {
            filePath = umbracoFile;
        }

        if (string.IsNullOrEmpty(filePath))
        {
            return NotFound(new { error = "Media file path not found" });
        }

        // Open the file first: one that cannot be read must not use up a download
        Stream? content;
        try
        {
            content = DownloadFile.Open(filePath, mediaFileManager, webHostEnvironment);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger?.LogWarning(ex, "The file of download link {DownloadLinkId} (media {MediaId}) may not be read", link.Id, mediaGuid);
            return Forbid();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "The file of download link {DownloadLinkId} (media {MediaId}) could not be read", link.Id, mediaGuid);
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { error = "The file cannot be downloaded just now. Please try again later." });
        }

        if (content == null)
        {
            return NotFound(new { error = "File not found" });
        }

        var isHandedOver = false;
        try
        {
            var result = await RecordAndCreateResultAsync(link, content, filePath, ct);
            isHandedOver = result is FileStreamResult;
            return result;
        }
        finally
        {
            if (!isHandedOver)
            {
                await content.DisposeAsync();
            }
        }
    }

    private async Task<IActionResult> RecordAndCreateResultAsync(DownloadLink link, Stream content, string filePath, CancellationToken ct)
    {
        // Atomically claim a download slot and increment download count (prevents MaxDownloads TOCTOU race)
        var recordResult = await digitalProductService.RecordDownloadAsync(link.Id, ct);
        if (!recordResult.Success)
        {
            var recordError = recordResult.Messages.FirstOrDefault()?.Message ?? "Download limit reached";
            if (recordError.Contains("limit reached", StringComparison.OrdinalIgnoreCase) ||
                recordError.Contains("revoked", StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = recordError });
            }

            if (recordError.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
                recordError.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(new { error = recordError });
            }

            return BadRequest(new { error = recordError });
        }

        // Determine content type
        var contentType = GetContentType(Path.GetExtension(filePath));
        var fileName = link.FileName;
        if (string.IsNullOrEmpty(Path.GetExtension(fileName)))
        {
            fileName += Path.GetExtension(filePath);
        }

        // The result disposes the stream
        return File(content, contentType, fileName);
    }

    /// <summary>
    /// Gets all download links for the current authenticated customer.
    /// </summary>
    [HttpGet("customer")]
    public async Task<IActionResult> GetCustomerDownloads([FromQuery] bool includeExpired = false, CancellationToken ct = default)
    {
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return Unauthorized(new { error = "Please sign in to access your downloads." });
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        if (customer == null || customer.IsAnonymized)
        {
            return NotFound(new { error = "Customer not found" });
        }

        var links = await digitalProductService.GetCustomerDownloadsAsync(
            new GetCustomerDownloadsParameters
            {
                CustomerId = customer.Id,
                IncludeExpired = includeExpired
            }, ct);

        var hiddenInvoiceIds = orderVisibilityService == null
            ? new HashSet<Guid>()
            : await orderVisibilityService.GetHiddenInvoiceIdsAsync(customer.Id, ct);
        var dtos = links.Where(l => !hiddenInvoiceIds.Contains(l.InvoiceId)).Select(MapToDto).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Gets all download links for a specific invoice.
    /// Requires authentication - verifies the customer owns the invoice.
    /// </summary>
    [HttpGet("invoice/{invoiceId:guid}")]
    public async Task<IActionResult> GetInvoiceDownloads(Guid invoiceId, CancellationToken ct)
    {
        // Verify user is authenticated
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return Unauthorized(new { error = "Please sign in to access your downloads." });
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        if (customer == null || customer.IsAnonymized)
        {
            return NotFound(new { error = "Customer not found" });
        }

        // Enforce store scope before ownership to prevent cross-store invoice existence oracles.
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null || (storeContext != null ? !invoice.StoreId.MatchesStoreScope(storeContext) : invoice.StoreId.HasValue))
        {
            return NotFound(new { error = "Invoice not found" });
        }

        // An order that the account only matches by an address its holder has not confirmed is not theirs either.
        if (invoice.CustomerId != customer.Id ||
            (orderVisibilityService != null && await orderVisibilityService.IsHiddenAsync(invoice, ct)))
        {
            return Forbid();
        }

        // Get the download links
        var links = await digitalProductService.GetInvoiceDownloadsAsync(invoiceId, ct);

        var dtos = links.Select(MapToDto).ToList();
        return Ok(dtos);
    }

    private static DownloadLinkDto MapToDto(DownloadLink link)
    {
        var now = DateTime.UtcNow;
        return new DownloadLinkDto
        {
            Id = link.Id,
            FileName = link.FileName,
            DownloadUrl = link.DownloadUrl,
            ExpiresUtc = link.ExpiresUtc,
            ProductName = "", // Could be populated from line item if needed
            MaxDownloads = link.MaxDownloads,
            DownloadCount = link.DownloadCount,
            RemainingDownloads = link.RemainingDownloads,
            LastDownloadUtc = link.LastDownloadUtc,
            IsExpired = link.ExpiresUtc.HasValue && link.ExpiresUtc < now,
            IsDownloadLimitReached = link.MaxDownloads.HasValue && link.DownloadCount >= link.MaxDownloads
        };
    }

    private static string GetContentType(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".mp3" => "audio/mpeg",
            ".mp4" => "video/mp4",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".epub" => "application/epub+zip",
            ".mobi" => "application/x-mobipocket-ebook",
            _ => "application/octet-stream"
        };
    }
}
