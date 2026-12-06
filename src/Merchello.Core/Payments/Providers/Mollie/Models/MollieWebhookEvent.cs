using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Mollie Next-Gen webhook event payload.
/// </summary>
internal sealed class MollieWebhookEvent
{
    public string? Resource { get; set; }

    public string? Id { get; set; }

    public string? Type { get; set; }

    public string? EntityId { get; set; }

    public string? CreatedAt { get; set; }

    [JsonPropertyName("_embedded")]
    public MollieWebhookEmbedded? Embedded { get; set; }
}
