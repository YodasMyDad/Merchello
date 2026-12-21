using Merchello.Core.Reporting.Services.Parameters;

namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Concrete paged report DTO for Sales sliced by a chosen commercial dimension.
/// </summary>
public class DimensionalSalesReportDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public SalesDimension Dimension { get; set; }
    public int TotalOrders { get; set; }
    public int TotalUnitsSold { get; set; }
    public decimal TotalGrossSales { get; set; }
    public decimal TotalDiscounts { get; set; }
    public decimal TotalReturns { get; set; }
    public decimal TotalNetSales { get; set; }
    public decimal TotalShipping { get; set; }
    public decimal TotalTaxes { get; set; }
    public decimal TotalSales { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public List<DimensionalSalesRowDto> Items { get; set; } = [];
}
