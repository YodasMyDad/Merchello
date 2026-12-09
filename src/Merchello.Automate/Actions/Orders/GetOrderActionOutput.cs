namespace Merchello.Automate.Actions.Orders;

public sealed class GetOrderActionOutput
{
    public bool Found { get; init; }
    public Guid OrderId { get; init; }
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public string Status { get; init; } = string.Empty;
    public string? ShippingProviderKey { get; init; }
    public string? ShippingServiceCode { get; init; }
    public string? ShippingServiceName { get; init; }
    public decimal ShippingCost { get; init; }
    public decimal? ShippingCostInStoreCurrency { get; init; }
    public string? FulfilmentProviderReference { get; init; }
    public int FulfilmentRetryCount { get; init; }
    public int ShipmentCount { get; init; }
    public IReadOnlyList<AutomateOrderLineItem> LineItems { get; init; } = [];
    public DateTime DateCreatedUtc { get; init; }
}
