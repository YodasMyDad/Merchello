using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Summary of a shipment for the confirmation page.
/// </summary>
public class ShipmentSummaryDto
{
    /// <summary>
    /// Name of the shipping method (e.g., "Standard Shipping").
    /// </summary>
    public string ShippingMethodName { get; set; } = "";

    /// <summary>
    /// Estimated delivery description (e.g., "5-7 business days").
    /// </summary>
    public string? DeliveryEstimate { get; set; }

    /// <summary>
    /// Shipping cost for this shipment.
    /// </summary>
    public decimal Cost { get; set; }

    /// <summary>
    /// Formatted shipping cost.
    /// </summary>
    public string FormattedCost { get; set; } = "";

    /// <summary>
    /// True when this shipment group is Click &amp; Collect local pickup.
    /// </summary>
    public bool IsLocalPickup { get; set; }

    /// <summary>
    /// Name of the pickup warehouse/store location when <see cref="IsLocalPickup"/> is true.
    /// </summary>
    public string? PickupWarehouseName { get; set; }

    /// <summary>
    /// Formatted pickup address summary when <see cref="IsLocalPickup"/> is true.
    /// </summary>
    public string? PickupAddressSummary { get; set; }

    /// <summary>
    /// Pickup instructions configured on the warehouse.
    /// </summary>
    public string? PickupInstructions { get; set; }

    /// <summary>
    /// Human-readable estimated ready time label (e.g., "Usually ready in 2 hours").
    /// </summary>
    public string? ExpectedReadyTimeLabel { get; set; }

    /// <summary>
    /// Weekly pickup operating hours configured on the pickup warehouse.
    /// </summary>
    public List<WarehousePickupHoursEntry> PickupOperatingHours { get; set; } = [];
}
