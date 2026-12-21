namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Concrete report DTO for Customer First-Time vs Returning split, LTV Percentiles, and Cohort Retention Matrix.
/// </summary>
public class CustomerCohortReportDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public int NewCustomerCount { get; set; }
    public int ReturningCustomerCount { get; set; }
    public decimal NewCustomerRevenue { get; set; }
    public decimal ReturningCustomerRevenue { get; set; }
    public int NewCustomerOrderCount { get; set; }
    public int ReturningCustomerOrderCount { get; set; }
    public decimal NewCustomerAverageOrderValue { get; set; }
    public decimal ReturningCustomerAverageOrderValue { get; set; }
    public decimal ReturningCustomerRatePercent { get; set; }
    public int TotalCustomersWithOrders { get; set; }
    public decimal AverageLtv { get; set; }
    public decimal MedianLtv { get; set; }
    public decimal P75Ltv { get; set; }
    public decimal P90Ltv { get; set; }
    public decimal AverageOrdersPerCustomer { get; set; }
    public decimal RepeatPurchaseRatePercent { get; set; }
    public int MaxMonthOffset { get; set; }
    public List<CustomerCohortRowDto> Cohorts { get; set; } = [];
}
