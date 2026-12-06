using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Response payload for PUT /payments/{id}/link on Quickpay API v10.
/// </summary>
internal sealed class QuickpayPaymentLinkResponse
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}
