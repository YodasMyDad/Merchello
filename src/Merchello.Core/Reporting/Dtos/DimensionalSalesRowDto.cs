namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Single row in the Dimensional Sales report (Channel, Store, Market, Country, Currency, Payment Provider, Discount Code, Vendor).
/// </summary>
public class DimensionalSalesRowDto
{
    public string DimensionKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? SecondaryLabel { get; set; }
    public int OrderCount { get; set; }
    public int UnitsSold { get; set; }
    public decimal GrossSales { get; set; }
    public decimal Discounts { get; set; }
    public decimal Returns { get; set; }
    public decimal NetSales { get; set; }
    public decimal Shipping { get; set; }
    public decimal Taxes { get; set; }
    public decimal TotalSales { get; set; }
    public decimal AverageOrderValue { get; set; }
    public decimal ShareOfSalesPercent { get; set; }
    public decimal? NativeTotalSales { get; set; }
    public string? NativeCurrencyCode { get; set; }
}
