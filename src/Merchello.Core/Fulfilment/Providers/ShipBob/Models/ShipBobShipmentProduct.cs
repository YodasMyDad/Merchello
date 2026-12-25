using System.Text.Json.Serialization;

namespace Merchello.Core.Fulfilment.Providers.ShipBob.Models;

/// <summary>
/// Product within a shipment.
/// </summary>
public sealed record ShipBobShipmentProduct
{
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    [JsonPropertyName("reference_id")]
    public string? ReferenceId { get; init; }

    [JsonPropertyName("sku")]
    public string? Sku { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>
    /// Units of this product. ShipBob's API does not send it: the quantities are on <see cref="InventoryItems"/>.
    /// </summary>
    [JsonPropertyName("quantity")]
    public int Quantity { get; init; }

    [JsonPropertyName("inventory_items")]
    public IReadOnlyList<ShipBobInventoryItem>? InventoryItems { get; init; }

    [JsonPropertyName("lot")]
    public string? Lot { get; init; }

    [JsonPropertyName("serial_numbers")]
    public IReadOnlyList<string>? SerialNumbers { get; init; }
}
