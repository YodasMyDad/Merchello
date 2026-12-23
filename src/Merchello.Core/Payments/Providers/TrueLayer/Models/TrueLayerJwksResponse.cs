using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerJwksResponse
{
    [JsonPropertyName("keys")]
    public List<TrueLayerJwkKey>? Keys { get; set; }
}
