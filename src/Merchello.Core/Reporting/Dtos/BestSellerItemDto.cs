namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// A single best-selling product row for analytics reporting.
/// </summary>
public class BestSellerItemDto
{
    public Guid? ProductId { get; set; }
    public Guid? ProductRootId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? VariantName { get; set; }
    public string? Vendor { get; set; }
    public int UnitsSold { get; set; }
    public int OrderCount { get; set; }
    public decimal GrossRevenue { get; set; }
    public decimal Discounts { get; set; }
    public decimal NetRevenue { get; set; }
    public decimal TotalCost { get; set; }
    public decimal GrossProfit { get; set; }
    public decimal GrossMarginPercent { get; set; }
}
