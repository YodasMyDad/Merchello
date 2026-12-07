namespace Merchello.Core.Warehouses.Services.Parameters;

/// <summary>
/// Parameters for transferring stock between warehouses
/// </summary>
public class TransferStockParameters
{
    /// <summary>
    /// The product ID
    /// </summary>
    public required Guid ProductId { get; init; }

    /// <summary>
    /// The source warehouse ID
    /// </summary>
    public required Guid FromWarehouseId { get; init; }

    /// <summary>
    /// The destination warehouse ID
    /// </summary>
    public required Guid ToWarehouseId { get; init; }

    /// <summary>
    /// The quantity to transfer
    /// </summary>
    public required int Quantity { get; init; }

    /// <summary>
    /// Optional reason for the transfer (recorded in inventory ledger).
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Optional actor name (e.g. backoffice user) recorded in the inventory ledger.
    /// </summary>
    public string? ActorName { get; init; }
}
