using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Carrier rate warning or error message included in EasyPost shipment/order responses.
/// </summary>
public class EasyPostMessage
{
    [JsonPropertyName("carrier")]
    public string? Carrier { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
