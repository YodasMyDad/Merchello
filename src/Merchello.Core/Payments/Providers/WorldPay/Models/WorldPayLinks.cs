using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPayLinks
{
    [JsonPropertyName("self")]
    public WorldPayLink? Self { get; set; }
}
