namespace Merchello.Core.Fulfilment.Models;

/// <summary>
/// Shipment update received from a fulfilment provider.
/// </summary>
public record FulfilmentShipmentUpdate
{
    public required string ProviderReference { get; init; }
    public required string ProviderShipmentId { get; init; }
    public string? TrackingNumber { get; init; }
    public string? TrackingUrl { get; init; }
    public string? Carrier { get; init; }
    public DateTime? ShippedDate { get; init; }
    public IReadOnlyList<FulfilmentShippedItem>? Items { get; init; }

    /// <summary>
    /// The provider cancelled this shipment. Only this shipment is cancelled; the order keeps going.
    /// </summary>
    public bool IsCancelled { get; init; }

    /// <summary>
    /// Whether the shipment has already been delivered. The customer then gets no late "on its way" message when Merchello
    /// learns of it only after the order was marked shipped.
    /// </summary>
    public bool IsDelivered { get; init; }

    /// <summary>
    /// The order's other shipments as they are at the provider now. They are applied together with this one, so that a
    /// shipment that replaces a cancelled one takes over its goods. Leave empty when the provider reports one at a time.
    /// </summary>
    public IReadOnlyList<FulfilmentShipmentUpdate>? OtherShipments { get; init; }

    /// <summary>
    /// The Merchello order ID, when the provider sends it back. An update for an order that does not exist here is then
    /// ignored instead of refused.
    /// </summary>
    public Guid? OrderId { get; init; }

    public Guid? ProviderConfigurationId { get; init; }
    public string? ProviderKey { get; init; }
}
