namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Warehouse filter option returned with the Inventory Valuation report.
/// </summary>
public class InventoryReportWarehouseOptionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Code { get; set; }
}
