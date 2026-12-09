using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPaySettlement
{
    [JsonPropertyName("auto")]
    public bool Auto { get; set; }
}
