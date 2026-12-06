namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Response payload for POST /v2/payments/{id}/captures.
/// </summary>
internal sealed class MollieCaptureResponse
{
    public string? Id { get; set; }

    public string? Status { get; set; }

    public MollieAmount? Amount { get; set; }

    public string? PaymentId { get; set; }
}
