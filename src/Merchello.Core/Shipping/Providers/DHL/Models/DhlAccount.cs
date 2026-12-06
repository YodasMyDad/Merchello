using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// DHL Express account entry for rate requests.
/// </summary>
public class DhlAccount
{
    [JsonPropertyName("typeCode")]
    public string TypeCode { get; set; } = "shipper";

    [JsonPropertyName("number")]
    public string Number { get; set; } = null!;
}
