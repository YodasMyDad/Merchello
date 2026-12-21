namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Value/label filter option returned by analytics reports for populating dropdown filters.
/// </summary>
public class ReportFilterOptionDto
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}
