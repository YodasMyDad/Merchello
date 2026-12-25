using System.Text.Json.Serialization;

namespace Merchello.Core.Fulfilment.Providers.ShipBob.Models;

/// <summary>
/// Webhook subscription response.
/// </summary>
public sealed record ShipBobWebhookSubscription
{
    /// <summary>
    /// Subscription ID. ShipBob uses text IDs for these.
    /// </summary>
    [JsonPropertyName("id")]
    public string? SubscriptionId { get; init; }

    /// <summary>
    /// The ID as a number, or 0 when ShipBob's ID is not a number. Use <see cref="SubscriptionId"/>.
    /// </summary>
    [JsonIgnore]
    public int Id { get; init; }

    [JsonPropertyName("topics")]
    public IReadOnlyList<string>? Topics { get; init; }

    /// <summary>
    /// The first subscribed topic. Use <see cref="Topics"/>.
    /// </summary>
    [JsonIgnore]
    public string? Topic { get; init; }

    [JsonPropertyName("url")]
    public string? SubscriptionUrl { get; init; }

    [JsonPropertyName("created_at")]
    public DateTime? CreatedAt { get; init; }

    /// <summary>
    /// Signing secret (<c>whsec_...</c>) that belongs in the provider's Webhook Secret field.
    /// </summary>
    [JsonPropertyName("secret")]
    public string? Secret { get; init; }
}
