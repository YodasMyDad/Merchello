using Merchello.Core.Products.Models;

namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// DTO representing a single immutable inventory ledger entry.
/// </summary>
public class InventoryMovementDto
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public Guid? ProductRootId { get; set; }
    public string? ProductName { get; set; }
    public string? Sku { get; set; }
    public Guid WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public InventoryMovementType MovementType { get; set; }
    public string MovementTypeLabel { get; set; } = string.Empty;
    public int QuantityDelta { get; set; }
    public int ReservedDelta { get; set; }
    public int StockBefore { get; set; }
    public int StockAfter { get; set; }
    public int ReservedBefore { get; set; }
    public int ReservedAfter { get; set; }
    public string? Reason { get; set; }
    public Guid? ReferenceId { get; set; }
    public string? ReferenceType { get; set; }
    public string? ActorName { get; set; }
    public DateTime DateCreatedUtc { get; set; }
}
