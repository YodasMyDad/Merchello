using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPayThreeDS
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("deviceData")]
    public WorldPayDeviceData? DeviceData { get; set; }

    [JsonPropertyName("challenge")]
    public WorldPayChallengeOptions? Challenge { get; set; }
}
