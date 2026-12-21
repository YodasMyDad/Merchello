using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Live shipment or Click &amp; Collect pickup tracking details shown on the persistent guest order status page.
/// </summary>
public class OrderStatusShipmentDto
{
    public Guid ShipmentId { get; set; }
    public ShipmentType ShipmentType { get; set; } = ShipmentType.Parcel;
    public bool IsLocalPickup { get; set; }
    public ShipmentStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public string? Carrier { get; set; }
    public string? TrackingNumber { get; set; }
    public string? TrackingUrl { get; set; }
    public DateTime? ShippedDate { get; set; }
    public DateTime? ActualDeliveryDate { get; set; }
    public DateTime? ReadyForPickupDate { get; set; }
    public DateTime? PickedUpDate { get; set; }
    public string? PickupWarehouseName { get; set; }
    public string? PickupAddressSummary { get; set; }
    public string? PickupInstructions { get; set; }
    public string? ExpectedReadyTimeLabel { get; set; }
    public List<WarehousePickupHoursEntry> PickupOperatingHours { get; set; } = [];
    public List<OrderStatusShipmentItemDto> Items { get; set; } = [];
}
