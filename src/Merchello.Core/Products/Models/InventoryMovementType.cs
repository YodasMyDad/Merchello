namespace Merchello.Core.Products.Models;

/// <summary>
/// Categorizes an immutable inventory ledger movement for a product variant at a warehouse.
/// </summary>
public enum InventoryMovementType
{
    /// <summary>
    /// Stock quantity was explicitly set to a new value (e.g., initial count or backoffice edit).
    /// </summary>
    ManualSet = 0,

    /// <summary>
    /// Stock quantity was adjusted by a positive or negative delta (e.g., restock, damage, shrinkage).
    /// </summary>
    ManualAdjustment = 10,

    /// <summary>
    /// Stock was reserved for an active order.
    /// </summary>
    Reserved = 20,

    /// <summary>
    /// A stock reservation was released (e.g., order cancelled before shipment).
    /// </summary>
    ReservationReleased = 30,

    /// <summary>
    /// Reserved stock was allocated/deducted upon shipment.
    /// </summary>
    Allocated = 40,

    /// <summary>
    /// Allocated stock was returned/restocked to on-hand inventory.
    /// </summary>
    AllocationReversed = 50,

    /// <summary>
    /// Allocated stock was returned to both on-hand and reserved inventory (e.g., shipment cancelled).
    /// </summary>
    AllocationRestoredToReservation = 60,

    /// <summary>
    /// Stock was transferred out to another warehouse.
    /// </summary>
    TransferOut = 70,

    /// <summary>
    /// Stock was transferred in from another warehouse.
    /// </summary>
    TransferIn = 80,

    /// <summary>
    /// Stock was updated by an external fulfilment/3PL inventory sync.
    /// </summary>
    FulfilmentSync = 90
}
