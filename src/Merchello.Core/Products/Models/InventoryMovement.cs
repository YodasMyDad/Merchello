using Merchello.Core.Shared.Extensions;
using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Immutable ledger entry recording every tracked stock and reservation mutation
/// for a product variant at a warehouse.
/// </summary>
public class InventoryMovement
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ProductId { get; set; }
    public virtual Product? Product { get; set; }

    public Guid WarehouseId { get; set; }
    public virtual Warehouse? Warehouse { get; set; }

    public InventoryMovementType MovementType { get; set; }

    /// <summary>
    /// Change to on-hand stock (StockAfter - StockBefore).
    /// </summary>
    public int QuantityDelta { get; set; }

    /// <summary>
    /// Change to reserved stock (ReservedAfter - ReservedBefore).
    /// </summary>
    public int ReservedDelta { get; set; }

    public int StockBefore { get; set; }
    public int StockAfter { get; set; }

    public int ReservedBefore { get; set; }
    public int ReservedAfter { get; set; }

    /// <summary>
    /// Optional human-readable reason (e.g., "Damaged in transit", "Supplier delivery").
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// Optional correlation ID (e.g., shared transfer GUID linking TransferOut and TransferIn, order ID, or sync log ID).
    /// </summary>
    public Guid? ReferenceId { get; set; }

    /// <summary>
    /// Optional reference category (e.g., "Transfer", "Order", "FulfilmentSync").
    /// </summary>
    public string? ReferenceType { get; set; }

    /// <summary>
    /// Optional actor name (e.g., backoffice user name or "System").
    /// </summary>
    public string? ActorName { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
