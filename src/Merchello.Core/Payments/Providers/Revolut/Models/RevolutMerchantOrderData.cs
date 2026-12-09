using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Merchant-supplied order reference data for Revolut Merchant API orders and refunds.
/// </summary>
internal sealed class RevolutMerchantOrderData
{
    [JsonPropertyName("reference")]
    public string? Reference { get; init; }
}
