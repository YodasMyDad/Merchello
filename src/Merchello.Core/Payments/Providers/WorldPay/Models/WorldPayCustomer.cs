using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPayCustomer
{
    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("ipAddress")]
    public string? IpAddress { get; set; }
}
