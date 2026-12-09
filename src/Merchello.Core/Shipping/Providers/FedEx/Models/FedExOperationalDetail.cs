using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Operational routing and commitment details returned in FedEx Rate API v1 responses.
/// </summary>
public class FedExOperationalDetail
{
    [JsonPropertyName("commitDate")]
    public string? CommitDate { get; set; }

    [JsonPropertyName("transitTime")]
    public string? TransitTime { get; set; }

    [JsonPropertyName("deliveryDay")]
    public string? DeliveryDay { get; set; }
}
