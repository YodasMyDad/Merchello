namespace Merchello.Automate.Actions.Orders;

public sealed class AutomateInvoiceOrderSummary
{
    public Guid OrderId { get; init; }
    public Guid WarehouseId { get; init; }
    public string Status { get; init; } = string.Empty;
    public decimal ShippingCost { get; init; }
    public int LineItemCount { get; init; }
    public int ShipmentCount { get; init; }
}
