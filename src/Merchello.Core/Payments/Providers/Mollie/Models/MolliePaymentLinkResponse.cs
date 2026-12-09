using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Response payload for POST /v2/payment-links.
/// </summary>
internal sealed class MolliePaymentLinkResponse
{
    public string? Id { get; set; }

    public string? Description { get; set; }

    public MollieAmount? Amount { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonPropertyName("_links")]
    public MolliePaymentLinks? Links { get; set; }
}
