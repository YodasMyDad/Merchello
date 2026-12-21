using System.Text.Json.Serialization;

namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Supported file formats for streaming financial and operational report exports.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportExportFormat
{
    Csv,
    Xlsx
}
