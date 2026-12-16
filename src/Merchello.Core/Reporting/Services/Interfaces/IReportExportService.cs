using Merchello.Core.Reporting.Models;
using Merchello.Core.Reporting.Services.Parameters;

namespace Merchello.Core.Reporting.Services.Interfaces;

/// <summary>
/// Streams financial and operational analytics reports to CSV or OpenXML XLSX files.
/// </summary>
public interface IReportExportService
{
    /// <summary>
    /// Resolves download metadata (sanitized filename and MIME content type) for a report export request.
    /// </summary>
    ReportExportDescriptor DescribeExport(ReportExportParameters parameters);

    /// <summary>
    /// Writes the requested report directly to <paramref name="outputStream"/> in CSV or XLSX format.
    /// </summary>
    Task WriteExportAsync(
        ReportExportParameters parameters,
        Stream outputStream,
        CancellationToken cancellationToken = default);
}
