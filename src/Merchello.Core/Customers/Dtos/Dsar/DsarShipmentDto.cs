using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Shipment record inside a DSAR exported order.
/// </summary>
public class DsarShipmentDto
{
    public Guid Id { get; set; }

    public string Status { get; set; } = string.Empty;

    public string ShipmentType { get; set; } = string.Empty;

    public string? Carrier { get; set; }

    public string? TrackingNumber { get; set; }

    public string? TrackingUrl { get; set; }

    public AddressDto? Address { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime? ShippedDateUtc { get; set; }

    public DateTime? ActualDeliveryDateUtc { get; set; }

    public DateTime? ReadyForPickupDateUtc { get; set; }

    public DateTime? PickedUpDateUtc { get; set; }

    public string? PickedUpBy { get; set; }
}
