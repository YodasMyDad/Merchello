using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Request payload for POST /payments/{id}/capture and POST /payments/{id}/refund on Quickpay API v10.
/// </summary>
internal sealed class QuickpayAmountRequest
{
    [JsonPropertyName("amount")]
    public required long Amount { get; set; }
}
