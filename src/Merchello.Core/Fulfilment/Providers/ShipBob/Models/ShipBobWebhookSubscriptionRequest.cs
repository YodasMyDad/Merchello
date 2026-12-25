using System.Text.Json.Serialization;

namespace Merchello.Core.Fulfilment.Providers.ShipBob.Models;

/// <summary>
/// Webhook subscription request.
/// </summary>
public sealed record ShipBobWebhookSubscriptionRequest
{
    [JsonIgnore]
    public required string Topic { get; init; }

    /// <summary>
    /// ShipBob takes a list of topics.
    /// </summary>
    [JsonPropertyName("topics")]
    public IReadOnlyList<string> Topics => [Topic];

    [JsonPropertyName("url")]
    public required string SubscriptionUrl { get; init; }
}
