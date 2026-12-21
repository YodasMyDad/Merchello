namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Monthly customer acquisition cohort row with retention percentages across subsequent months.
/// </summary>
public class CustomerCohortRowDto
{
    public string CohortMonth { get; set; } = string.Empty;
    public int CohortSize { get; set; }
    public decimal CohortTotalRevenue { get; set; }
    public decimal AverageCohortLtv { get; set; }
    public List<CustomerCohortPeriodCellDto> Periods { get; set; } = [];
}
