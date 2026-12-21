namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for the Product &amp; SKU Performance report.
/// </summary>
public class ProductPerformanceReportParameters
{
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public ProductPerformanceGroupBy GroupBy { get; init; } = ProductPerformanceGroupBy.Sku;
    public string? Search { get; init; }
    public string? SortBy { get; init; }
    public string? SortDir { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
