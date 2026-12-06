namespace Merchello.Core.Shipping.Services.Parameters;

/// <summary>
/// Parameters for updating shipment tracking information
/// </summary>
public class UpdateShipmentParameters
{
    /// <summary>
    /// The shipment to update
    /// </summary>
    public Guid ShipmentId { get; set; }

    /// <summary>
    /// Carrier name (null = don't update)
    /// </summary>
    public string? Carrier { get; set; }

    /// <summary>
    /// Tracking number (null = don't update)
    /// </summary>
    public string? TrackingNumber { get; set; }

    /// <summary>
    /// Tracking URL (null = don't update)
    /// </summary>
    public string? TrackingUrl { get; set; }

    /// <summary>
    /// Actual delivery date (null = don't update unless ClearActualDeliveryDate is true)
    /// </summary>
    public DateTime? ActualDeliveryDate { get; set; }

    /// <summary>
    /// When true, clears ActualDeliveryDate and reverts a Delivered shipment back to Shipped.
    /// </summary>
    public bool ClearActualDeliveryDate { get; set; }
}
