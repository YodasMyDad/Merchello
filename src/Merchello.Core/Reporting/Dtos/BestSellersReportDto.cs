namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Concrete report DTO for top-selling products within a date range.
/// </summary>
public class BestSellersReportDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public int TotalUnitsSold { get; set; }
    public decimal TotalNetRevenue { get; set; }
    public List<BestSellerItemDto> Items { get; set; } = [];
}
