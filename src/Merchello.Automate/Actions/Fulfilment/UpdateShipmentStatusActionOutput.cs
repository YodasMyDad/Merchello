namespace Merchello.Automate.Actions.Fulfilment;

public sealed class UpdateShipmentStatusActionOutput
{
    public Guid ShipmentId { get; init; }
    public Guid OrderId { get; init; }
    public string Status { get; init; } = string.Empty;
    public string? Carrier { get; init; }
    public string? TrackingNumber { get; init; }
    public string? TrackingUrl { get; init; }
}
