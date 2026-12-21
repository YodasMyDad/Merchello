namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for the Dimensional Sales report.
/// </summary>
public class DimensionalSalesReportParameters
{
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public SalesDimension Dimension { get; init; } = SalesDimension.Channel;
    public string? SortBy { get; init; }
    public string? SortDir { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
