using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.ShopPay.Models;

/// <summary>
/// Name/value pair carried in Shopify order note_attributes.
/// </summary>
internal sealed class ShopPayNoteAttribute
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("value")]
    public string? Value { get; init; }
}
