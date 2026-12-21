using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// PayPal subscription webhook billing_info payload segment.
/// </summary>
internal class PayPalWebhookSubscriptionBillingInfo
{
    [JsonPropertyName("next_billing_time")]
    public string? NextBillingTime { get; set; }

    [JsonPropertyName("failed_payments_count")]
    public int? FailedPaymentsCount { get; set; }
}
