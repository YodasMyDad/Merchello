using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Transit day bounds returned inside FedEx Rate API v1 commit objects.
/// Supports both the structured object schema and legacy string values via <see cref="FedExTransitDaysJsonConverter"/>.
/// </summary>
public class FedExTransitDays
{
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("minimumTransitTime")]
    public string? MinimumTransitTime { get; set; }

    [JsonPropertyName("maximumTransitTime")]
    public string? MaximumTransitTime { get; set; }
}
