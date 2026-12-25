namespace Merchello.Core.Seo.Services;

/// <summary>
/// A row of a redirect CSV file after its own values were checked. <see cref="Error"/> is set when it cannot be imported.
/// </summary>
internal sealed record UrlRedirectCsvRow(int LineNumber)
{
    public string SourcePath { get; init; } = string.Empty;
    public string TargetPath { get; init; } = string.Empty;
    public int StatusCode { get; init; }
    public string? Culture { get; init; }
    public string CultureKey { get; init; } = string.Empty;
    public string? Error { get; init; }
}
