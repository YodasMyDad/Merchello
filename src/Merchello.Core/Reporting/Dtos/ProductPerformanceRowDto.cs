namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Single row in the Product &amp; SKU Performance report (grouped by SKU, Product, Collection, or Vendor).
/// </summary>
public class ProductPerformanceRowDto
{
    public string GroupKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? SecondaryLabel { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? ProductRootId { get; set; }
    public Guid? CollectionId { get; set; }
    public string? Vendor { get; set; }
    public int UnitsSold { get; set; }
    public int OrderCount { get; set; }
    public decimal GrossRevenue { get; set; }
    public decimal Discounts { get; set; }
    public decimal ReturnsAmount { get; set; }
    public decimal NetRevenue { get; set; }
    public decimal TotalCost { get; set; }
    public decimal GrossProfit { get; set; }
    public decimal GrossMarginPercent { get; set; }
    public int UnitsReturned { get; set; }
    public decimal ReturnRatePercent { get; set; }
}
