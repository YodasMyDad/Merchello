namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Request payload for PATCH /v2/payment-links/{id} (e.g., archiving a payment link that cannot be deleted).
/// </summary>
internal sealed class MollieUpdatePaymentLinkRequest
{
    public bool? Archived { get; set; }

    public bool? Testmode { get; set; }
}
