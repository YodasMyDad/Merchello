namespace Merchello.Core.Fulfilment.Models;

/// <summary>
/// Request to submit an order to a fulfilment provider.
/// </summary>
public record FulfilmentOrderRequest
{
    public required Guid OrderId { get; init; }
    public required string OrderNumber { get; init; }
    public DateTime? OrderDateUtc { get; init; }
    public required IReadOnlyList<FulfilmentLineItem> LineItems { get; init; }
    public required FulfilmentAddress ShippingAddress { get; init; }
    public FulfilmentAddress? BillingAddress { get; init; }
    public string? CustomerEmail { get; init; }
    public string? CustomerPhone { get; init; }
    public string? ShippingServiceCode { get; init; }
    public string? CurrencyCode { get; init; }
    public string? StoreCurrencyCode { get; init; }
    public DateTime? RequestedDeliveryDate { get; init; }
    public string? InternalNotes { get; init; }
    public string? CustomerNote { get; init; }
    public string? DeliveryInstructions { get; init; }
    public bool IsGift { get; init; }
    public string? GiftMessage { get; init; }
    public Dictionary<string, object> ExtendedData { get; init; } = [];
}
