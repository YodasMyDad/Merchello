using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// FedEx Rate API request body.
/// </summary>
public class FedExRateRequest
{
    [JsonPropertyName("accountNumber")]
    public FedExAccountNumber AccountNumber { get; set; } = null!;

    /// <summary>
    /// Root-level FedEx Rate API v1 control parameters (including returnTransitTimes).
    /// </summary>
    [JsonPropertyName("rateRequestControlParameters")]
    public FedExRateRequestControlParameters? RateRequestControlParameters { get; set; } = new();

    [JsonPropertyName("requestedShipment")]
    public FedExRequestedShipment RequestedShipment { get; set; } = null!;
}
