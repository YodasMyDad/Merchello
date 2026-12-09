using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Status details (e.g., denial or reversal reason) inside a PayPal webhook resource.
/// </summary>
internal class PayPalWebhookStatusDetails
{
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}
