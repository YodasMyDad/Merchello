namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Response payload for POST /v2/payments/{id}/refunds.
/// </summary>
internal sealed class MollieRefundResponse
{
    public string? Id { get; set; }

    public string? Status { get; set; }

    public MollieAmount? Amount { get; set; }

    public string? PaymentId { get; set; }
}
