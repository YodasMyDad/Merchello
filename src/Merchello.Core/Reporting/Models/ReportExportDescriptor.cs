using Merchello.Core.Reporting.Services.Parameters;

namespace Merchello.Core.Reporting.Models;

/// <summary>
/// Metadata describing a generated report export download.
/// </summary>
public sealed record ReportExportDescriptor(
    string FileName,
    string ContentType,
    ReportExportFormat Format);
