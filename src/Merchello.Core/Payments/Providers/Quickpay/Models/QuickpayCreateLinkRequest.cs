using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Request payload for PUT /payments/{id}/link on Quickpay API v10.
/// </summary>
internal sealed class QuickpayCreateLinkRequest
{
    [JsonPropertyName("amount")]
    public required long Amount { get; set; }

    [JsonPropertyName("continue_url")]
    public string? ContinueUrl { get; set; }

    [JsonPropertyName("cancel_url")]
    public string? CancelUrl { get; set; }

    [JsonPropertyName("callback_url")]
    public string? CallbackUrl { get; set; }

    [JsonPropertyName("auto_capture")]
    public bool? AutoCapture { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("payment_methods")]
    public string? PaymentMethods { get; set; }

    [JsonPropertyName("customer_email")]
    public string? CustomerEmail { get; set; }
}
