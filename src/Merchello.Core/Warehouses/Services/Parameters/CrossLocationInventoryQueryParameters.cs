namespace Merchello.Core.Warehouses.Services.Parameters;

/// <summary>
/// Query parameters for cross-location inventory listing (works in both Simple Mode and Enterprise Mode).
/// </summary>
public class CrossLocationInventoryQueryParameters
{
    /// <summary>
    /// Optional warehouse filter. When null, returns stock rows across all accessible warehouses in the active store.
    /// </summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>
    /// Optional search term matching product name, variant name, SKU, vendor, or warehouse name.
    /// </summary>
    public string? Search { get; set; }

    /// <summary>
    /// Optional stock status filter: all, in-stock, low-stock, out-of-stock, backordered, untracked.
    /// </summary>
    public string? StockStatus { get; set; }

    /// <summary>
    /// Shortcut boolean filter for low-stock rows.
    /// </summary>
    public bool LowStockOnly { get; set; }

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}
