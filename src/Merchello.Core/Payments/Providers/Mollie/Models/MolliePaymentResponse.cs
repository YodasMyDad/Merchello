using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Response payload for Mollie payment resources (and embedded webhook entities).
/// </summary>
internal sealed class MolliePaymentResponse
{
    public string? Resource { get; set; }

    public string? Id { get; set; }

    public string? Status { get; set; }

    public MollieAmount? Amount { get; set; }

    public MollieAmount? AmountRefunded { get; set; }

    public MollieAmount? AmountRemaining { get; set; }

    [JsonPropertyName("amountChargedBack")]
    public MollieAmount? AmountChargedBack { get; set; }

    public bool? IsCancelable { get; set; }

    public string? Description { get; set; }

    public string? Method { get; set; }

    public string? PaymentId { get; set; }

    public JsonElement? Reason { get; set; }

    public string? CreatedAt { get; set; }

    public string? ReversedAt { get; set; }

    public JsonElement? Metadata { get; set; }

    [JsonPropertyName("_embedded")]
    public MolliePaymentEmbedded? Embedded { get; set; }

    [JsonPropertyName("_links")]
    public MolliePaymentLinks? Links { get; set; }
}
