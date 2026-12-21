namespace Merchello.Core.Shipping.Models;

/// <summary>
/// Represents the lifecycle status of a shipment
/// </summary>
public enum ShipmentStatus
{
    /// <summary>
    /// Shipment has been created, warehouse is preparing items for shipment
    /// </summary>
    Preparing = 0,

    /// <summary>
    /// Shipment has been handed to the carrier (tracking info may be available)
    /// </summary>
    Shipped = 10,

    /// <summary>
    /// Local pickup order is packed and ready for customer collection at the store/warehouse
    /// </summary>
    ReadyForPickup = 15,

    /// <summary>
    /// Shipment has been delivered to the customer
    /// </summary>
    Delivered = 20,

    /// <summary>
    /// Local pickup order has been collected by the customer
    /// </summary>
    PickedUp = 25,

    /// <summary>
    /// Shipment has been cancelled
    /// </summary>
    Cancelled = 30
}
