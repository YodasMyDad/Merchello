using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Fulfilment;

public sealed class ShipmentStatusChangedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid ShipmentId { get; init; }
    public Guid OrderId { get; init; }
    public Guid? InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid WarehouseId { get; init; }
    public string OldStatus { get; init; } = string.Empty;
    public string NewStatus { get; init; } = string.Empty;
    public string? Carrier { get; init; }
    public string? TrackingNumber { get; init; }
    public string? TrackingUrl { get; init; }
    public string? CustomerEmail { get; init; }
}
