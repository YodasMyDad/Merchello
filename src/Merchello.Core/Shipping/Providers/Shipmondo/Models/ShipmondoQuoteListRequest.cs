using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Request payload for Shipmondo API v3 POST /quotes/list.
/// </summary>
public class ShipmondoQuoteListRequest
{
    [JsonPropertyName("sender")]
    public ShipmondoAddress Sender { get; set; } = null!;

    [JsonPropertyName("receiver")]
    public ShipmondoAddress Receiver { get; set; } = null!;

    [JsonPropertyName("parcels")]
    public List<ShipmondoParcel> Parcels { get; set; } = [];
}
