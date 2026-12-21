using Merchello.Core.Reporting.Services.Parameters;

namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Concrete paged report DTO for Product &amp; SKU Performance.
/// </summary>
public class ProductPerformanceReportDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public ProductPerformanceGroupBy GroupBy { get; set; }
    public int TotalOrderCount { get; set; }
    public int TotalUnitsSold { get; set; }
    public int TotalUnitsReturned { get; set; }
    public decimal OverallReturnRatePercent { get; set; }
    public decimal TotalGrossRevenue { get; set; }
    public decimal TotalDiscounts { get; set; }
    public decimal TotalReturnsAmount { get; set; }
    public decimal TotalNetRevenue { get; set; }
    public decimal TotalCost { get; set; }
    public decimal TotalGrossProfit { get; set; }
    public decimal OverallGrossMarginPercent { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public List<ProductPerformanceRowDto> Items { get; set; } = [];
}
