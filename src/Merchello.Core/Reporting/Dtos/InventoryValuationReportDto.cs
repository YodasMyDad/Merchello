using Merchello.Core.Reporting.Services.Parameters;

namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Concrete paged report DTO for Inventory Valuation, Sell-Through, Low Stock &amp; Dead Stock.
/// </summary>
public class InventoryValuationReportDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public InventoryHealthFilter Filter { get; set; }
    public int DeadStockDays { get; set; }
    public int LowStockThreshold { get; set; }
    public int TotalSkus { get; set; }
    public int TotalOnHandUnits { get; set; }
    public int TotalReservedUnits { get; set; }
    public int TotalAvailableUnits { get; set; }
    public int TotalBackorderedUnits { get; set; }
    public decimal TotalInventoryCostValue { get; set; }
    public decimal TotalInventoryRetailValue { get; set; }
    public decimal AverageSellThroughRatePercent { get; set; }
    public int LowStockCount { get; set; }
    public int OutOfStockCount { get; set; }
    public int DeadStockCount { get; set; }
    public decimal DeadStockCostValue { get; set; }
    public int FilteredTotalOnHandUnits { get; set; }
    public int FilteredTotalReservedUnits { get; set; }
    public int FilteredTotalAvailableUnits { get; set; }
    public decimal FilteredTotalInventoryCostValue { get; set; }
    public decimal FilteredTotalInventoryRetailValue { get; set; }
    public int FilteredTotalUnitsSold { get; set; }
    public decimal FilteredAverageSellThroughRatePercent { get; set; }
    public List<InventoryReportWarehouseOptionDto> Warehouses { get; set; } = [];
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public List<InventoryValuationRowDto> Items { get; set; } = [];
}
