using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Root-level control parameters for FedEx Rate and Transit Times API v1 requests.
/// </summary>
public class FedExRateRequestControlParameters
{
    [JsonPropertyName("returnTransitTimes")]
    public bool ReturnTransitTimes { get; set; } = true;

    [JsonPropertyName("servicesNeededOnRateFailure")]
    public bool ServicesNeededOnRateFailure { get; set; } = true;

    [JsonPropertyName("rateSortOrder")]
    public string? RateSortOrder { get; set; }
}
