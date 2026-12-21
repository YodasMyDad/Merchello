namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Single monthly retention cell within a customer acquisition cohort row.
/// </summary>
public class CustomerCohortPeriodCellDto
{
    public int MonthOffset { get; set; }
    public int ActiveCustomers { get; set; }
    public decimal RetentionRatePercent { get; set; }
    public decimal Revenue { get; set; }
}
