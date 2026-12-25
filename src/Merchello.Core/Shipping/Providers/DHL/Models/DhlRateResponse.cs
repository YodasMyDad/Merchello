using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// DHL Express MyDHL API POST /rates response payload.
/// </summary>
public class DhlRateResponse
{
    [JsonPropertyName("products")]
    public List<DhlProduct>? Products { get; set; }

    [JsonIgnore]
    public List<string> Errors { get; set; } = [];

    /// <summary>
    /// Set when the answer means that the service itself has a problem.
    /// </summary>
    [JsonIgnore]
    public CarrierOutageKind? Outage { get; set; }
}
