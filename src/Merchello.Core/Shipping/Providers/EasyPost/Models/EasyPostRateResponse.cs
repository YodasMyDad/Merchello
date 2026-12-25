using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Response payload containing rates and carrier messages from EasyPost shipments or orders.
/// </summary>
public class EasyPostRateResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("rates")]
    public List<EasyPostRate>? Rates { get; set; }

    [JsonPropertyName("messages")]
    public List<EasyPostMessage>? Messages { get; set; }

    [JsonPropertyName("shipments")]
    public List<EasyPostOrderShipmentResponse>? Shipments { get; set; }

    [JsonIgnore]
    public List<string> Errors { get; set; } = [];

    /// <summary>
    /// Set when the answer means that the service itself has a problem.
    /// </summary>
    [JsonIgnore]
    public CarrierOutageKind? Outage { get; set; }
}
