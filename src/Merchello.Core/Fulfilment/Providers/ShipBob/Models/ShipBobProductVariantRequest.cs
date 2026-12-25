using System.Text.Json.Serialization;

namespace Merchello.Core.Fulfilment.Providers.ShipBob.Models;

/// <summary>
/// Variant within a ShipBob product creation or update request.
/// </summary>
public sealed record ShipBobProductVariantRequest
{
    /// <summary>
    /// Existing variant to update. Leave empty when the product is created.
    /// </summary>
    [JsonPropertyName("id")]
    public long? Id { get; init; }

    [JsonPropertyName("sku")]
    public string? Sku { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("barcodes")]
    public IReadOnlyList<ShipBobBarcode>? Barcodes { get; init; }
}
