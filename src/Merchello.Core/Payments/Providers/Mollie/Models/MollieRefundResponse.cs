using System.Text.Json;

namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Response payload for POST /v2/payments/{id}/refunds (and refunds embedded in a payment).
/// </summary>
internal sealed class MollieRefundResponse
{
    public string? Id { get; set; }

    public string? Status { get; set; }

    public MollieAmount? Amount { get; set; }

    public string? PaymentId { get; set; }

    public string? CreatedAt { get; set; }

    public JsonElement? Metadata { get; set; }
}
