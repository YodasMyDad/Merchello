using Merchello.Core.Accounting.Models;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Order fulfillment state showing shipped vs unshipped items
/// </summary>
public class OrderFulfillmentDto
{
    public Guid OrderId { get; set; }
    public Guid WarehouseId { get; set; }
    public string WarehouseName { get; set; } = string.Empty;
    public OrderStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public bool IsCancelled { get; set; }
    public ShipmentType FulfillmentType { get; set; } = ShipmentType.Parcel;
    public bool IsLocalPickup { get; set; }
    public string? PickupAddressSummary { get; set; }
    public string? PickupInstructions { get; set; }
    public string? ExpectedReadyTimeLabel { get; set; }
    public string DeliveryMethod { get; set; } = string.Empty;
    public string? FulfilmentProviderKey { get; set; }
    public string? FulfilmentProviderName { get; set; }
    public string? FulfilmentProviderReference { get; set; }
    public List<FulfillmentLineItemDto> LineItems { get; set; } = [];
    public List<ShipmentDetailDto> Shipments { get; set; } = [];
}
