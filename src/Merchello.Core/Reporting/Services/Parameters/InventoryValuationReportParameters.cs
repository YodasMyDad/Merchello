namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for the Inventory Valuation, Sell-Through, Low Stock &amp; Dead Stock report.
/// </summary>
public class InventoryValuationReportParameters
{
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public Guid? WarehouseId { get; init; }
    public InventoryHealthFilter Filter { get; init; } = InventoryHealthFilter.All;
    public int DeadStockDays { get; init; } = 60;
    public bool IncludeUntracked { get; init; }
    public string? Search { get; init; }
    public string? SortBy { get; init; }
    public string? SortDir { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
