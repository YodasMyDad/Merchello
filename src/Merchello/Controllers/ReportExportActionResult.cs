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

        // Buffer both CSV and XLSX through FileBufferingWriteStream (1 MB memory threshold before spilling to temp disk)
        // so report queries execute completely before response download headers are committed, ensuring errors still
        // flow cleanly through ASP.NET Core's JSON error pipeline without corrupting attachment headers.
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
