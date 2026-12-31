namespace Merchello.Core.Warehouses.Services.Parameters;

/// <summary>
/// Parameters for setting product stock levels
/// </summary>
public class SetProductStockParameters
{
    /// <summary>
    /// The product ID
    /// </summary>
    public required Guid ProductId { get; init; }

    /// <summary>
    /// The warehouse ID
    /// </summary>
    public required Guid WarehouseId { get; init; }

    /// <summary>
    /// The stock quantity
    /// </summary>
    public required int Stock { get; init; }

    /// <summary>
    /// Optional reorder point threshold
    /// </summary>
    public int? ReorderPoint { get; init; }

    /// <summary>
    /// Optional reorder quantity
    /// </summary>
    public int? ReorderQuantity { get; init; }

    /// <summary>
    /// Optional reason for the stock change (recorded in inventory ledger).
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Optional actor name (e.g. backoffice user) recorded in the inventory ledger.
    /// </summary>
    public string? ActorName { get; init; }

    /// <summary>
    /// Optional ID for the entry in the inventory ledger. If the ledger has this ID, the stock was already changed for
    /// this request: it stays as it is, and the result has a warning.
    /// </summary>
    public Guid? MovementId { get; init; }
}
