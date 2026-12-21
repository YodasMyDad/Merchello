namespace Merchello.Core.Shipping.Dtos;

/// <summary>
/// Request to create a new shipment
/// </summary>
public class CreateShipmentDto
{
    /// <summary>
    /// Line items to include in shipment. Key: LineItemId, Value: Quantity
    /// </summary>
    public Dictionary<Guid, int> LineItems { get; set; } = [];

    /// <summary>
    /// Carrier name (e.g., "UPS", "FedEx", "DHL")
    /// </summary>
    public string? Carrier { get; set; }

    /// <summary>
    /// Tracking number for the shipment
    /// </summary>
    public string? TrackingNumber { get; set; }

    /// <summary>
    /// URL to track the shipment
    /// </summary>
    public string? TrackingUrl { get; set; }

    /// <summary>
    /// When true, immediately transitions the created shipment to Shipped status (or ReadyForPickup for local pickup orders).
    /// </summary>
    public bool MarkAsShipped { get; set; }

    /// <summary>
    /// When true on a local pickup order, immediately transitions the created pickup shipment to ReadyForPickup status.
    /// </summary>
    public bool MarkAsReadyForPickup { get; set; }
}
