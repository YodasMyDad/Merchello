namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Line item summary displayed inside a shipment or pickup card on the guest order status page.
/// </summary>
public class OrderStatusShipmentItemDto
{
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public int Quantity { get; set; }
}
