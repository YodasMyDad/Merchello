using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Paginated payment list response returned by GET /v2/payment-links/{id}/payments.
/// </summary>
internal sealed class MolliePaymentListResponse
{
    public int Count { get; set; }

    [JsonPropertyName("_embedded")]
    public MolliePaymentListEmbedded? Embedded { get; set; }
}
