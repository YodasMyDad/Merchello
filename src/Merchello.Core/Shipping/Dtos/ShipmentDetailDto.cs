using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Dtos;

/// <summary>
/// Full shipment details for display
/// </summary>
public class ShipmentDetailDto
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public Guid? InvoiceId { get; set; }
    public string? InvoiceNumber { get; set; }

    /// <summary>
    /// Current status of the shipment
    /// </summary>
    public ShipmentStatus Status { get; set; }

    /// <summary>
    /// Human-readable status label (e.g., "Preparing", "Shipped")
    /// </summary>
    public string StatusLabel { get; set; } = string.Empty;

    /// <summary>
    /// CSS class for status badge styling
    /// </summary>
    public string StatusCssClass { get; set; } = string.Empty;

    /// <summary>
    /// Whether this shipment is a standard carrier parcel or Click &amp; Collect local pickup.
    /// </summary>
    public ShipmentType ShipmentType { get; set; } = ShipmentType.Parcel;

    /// <summary>
    /// True when this shipment is a Click &amp; Collect local pickup.
    /// </summary>
    public bool IsLocalPickup { get; set; }

    public string? Carrier { get; set; }
    public string? TrackingNumber { get; set; }
    public string? TrackingUrl { get; set; }
    public DateTime DateCreated { get; set; }

    /// <summary>
    /// Date the shipment was handed to the carrier
    /// </summary>
    public DateTime? ShippedDate { get; set; }

    public DateTime? ActualDeliveryDate { get; set; }

    /// <summary>
    /// UTC timestamp when a local pickup shipment was marked ready for collection.
    /// </summary>
    public DateTime? ReadyForPickupDate { get; set; }

    /// <summary>
    /// UTC timestamp when a local pickup shipment was collected by the customer.
    /// </summary>
    public DateTime? PickedUpDate { get; set; }

    /// <summary>
    /// Optional name of the person who collected the pickup order.
    /// </summary>
    public string? PickedUpBy { get; set; }

    /// <summary>
    /// Backoffice staff member who confirmed pickup collection.
    /// </summary>
    public string? PickupConfirmedByUser { get; set; }

    public List<ShipmentLineItemDto> LineItems { get; set; } = [];

    /// <summary>
    /// Whether the shipment can be marked as shipped (parcel shipment in Preparing status)
    /// </summary>
    public bool CanMarkAsShipped { get; set; }

    /// <summary>
    /// Whether the shipment can be marked as delivered (parcel shipment in Shipped status)
    /// </summary>
    public bool CanMarkAsDelivered { get; set; }

    /// <summary>
    /// Whether a local pickup shipment can be marked ready for pickup (Preparing status)
    /// </summary>
    public bool CanMarkAsReadyForPickup { get; set; }

    /// <summary>
    /// Whether a local pickup shipment can be confirmed as picked up (ReadyForPickup status)
    /// </summary>
    public bool CanMarkAsPickedUp { get; set; }

    /// <summary>
    /// Whether the shipment can be cancelled (not in terminal state)
    /// </summary>
    public bool CanCancel { get; set; }
}
