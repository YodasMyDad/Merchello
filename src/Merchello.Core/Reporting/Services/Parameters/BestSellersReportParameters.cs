namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for the Best Sellers report.
/// </summary>
public class BestSellersReportParameters
{
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public int Take { get; init; } = 10;
}
