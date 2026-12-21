namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Single SKU/warehouse row in the Inventory Valuation, Sell-Through, Low Stock &amp; Dead Stock report.
/// </summary>
public class InventoryValuationRowDto
{
    public Guid ProductId { get; set; }
    public Guid ProductRootId { get; set; }
    public Guid WarehouseId { get; set; }
    public string WarehouseName { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string? VariantName { get; set; }
    public string? Vendor { get; set; }
    public bool TrackStock { get; set; }
    public int OnHand { get; set; }
    public int Reserved { get; set; }
    public int Available { get; set; }
    public int EffectiveReorderPoint { get; set; }
    public decimal UnitCost { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal InventoryCostValue { get; set; }
    public decimal InventoryRetailValue { get; set; }
    public int UnitsSoldInPeriod { get; set; }
    public decimal SellThroughRatePercent { get; set; }
    public DateTime? LastSoldUtc { get; set; }
    public int? DaysSinceLastSale { get; set; }
    public int? DaysOfInventoryRemaining { get; set; }
    public string HealthStatus { get; set; } = string.Empty;
    public bool IsLowStock { get; set; }
    public bool IsOutOfStock { get; set; }
    public bool IsDeadStock { get; set; }
}
