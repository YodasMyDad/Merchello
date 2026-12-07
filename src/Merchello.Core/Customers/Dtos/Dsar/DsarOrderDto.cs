namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Fulfillment order record inside a DSAR exported invoice.
/// </summary>
public class DsarOrderDto
{
    public Guid Id { get; set; }

    public string Status { get; set; } = string.Empty;

    public string? ShippingServiceName { get; set; }

    public decimal ShippingCost { get; set; }

    public DateTime? RequestedDeliveryDateUtc { get; set; }

    public DateTime? ShippedDateUtc { get; set; }

    public DateTime? CompletedDateUtc { get; set; }

    public DateTime? CancelledDateUtc { get; set; }

    public List<DsarLineItemDto> LineItems { get; set; } = [];

    public List<DsarShipmentDto> Shipments { get; set; } = [];
}
