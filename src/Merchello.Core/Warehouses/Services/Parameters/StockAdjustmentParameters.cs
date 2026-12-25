namespace Merchello.Core.Warehouses.Services.Parameters;

public class StockAdjustmentParameters
{
    public required Guid ProductId { get; set; }
    public required Guid WarehouseId { get; set; }
    public required int Adjustment { get; set; }
    public string? Reason { get; set; }
    public string? ActorName { get; set; }

    /// <summary>
    /// Optional ID for the entry in the inventory ledger. If the ledger has this ID, the stock was already changed for
    /// this request: it stays as it is, and the result has a warning.
    /// </summary>
    public Guid? MovementId { get; init; }
}

