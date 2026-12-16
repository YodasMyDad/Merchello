using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Merchello.Controllers;

/// <summary>
/// Streams CSV or OpenXML XLSX reports asynchronously to the HTTP response without triggering
/// synchronous Kestrel I/O or holding arbitrarily large workbooks in memory.
/// </summary>
internal sealed class ReportExportActionResult(
    IReportExportService exportService,
    ReportExportParameters parameters) : ActionResult
{
    private const int MemoryThresholdBytes = 1024 * 1024; // 1 MB before spilling to temp file

    public override async Task ExecuteResultAsync(ActionContext context)
    {
        var ct = context.HttpContext.RequestAborted;
        var descriptor = exportService.DescribeExport(parameters);
        var response = context.HttpContext.Response;

        if (parameters.Format == ReportExportFormat.Csv)
        {
            ApplyHeaders(response, descriptor.ContentType, descriptor.FileName);
            await exportService.WriteExportAsync(parameters, response.Body, ct);
            return;
        }

        // OpenXML (.xlsx) uses ZipArchive which requires seekable or buffered central directory writes.
        // FileBufferingWriteStream keeps small workbooks in memory and spills large ones to temp disk,
        // then drains asynchronously to Kestrel Response.Body.
        await using var buffer = new FileBufferingWriteStream(memoryThreshold: MemoryThresholdBytes);
        await exportService.WriteExportAsync(parameters, buffer, ct);

        ApplyHeaders(response, descriptor.ContentType, descriptor.FileName);
        response.ContentLength = buffer.Length;
        await buffer.DrainBufferAsync(response.Body, ct);
    }

    private static void ApplyHeaders(HttpResponse response, string contentType, string fileName)
    {
        response.ContentType = contentType;
        var disposition = new ContentDispositionHeaderValue("attachment")
        {
            FileName = fileName,
            FileNameStar = fileName
        };
        response.Headers[HeaderNames.ContentDisposition] = disposition.ToString();
        response.Headers[HeaderNames.CacheControl] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }
}
