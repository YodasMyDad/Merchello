namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Embedded payments collection returned by Mollie list endpoints such as GET /v2/payment-links/{id}/payments.
/// </summary>
internal sealed class MolliePaymentListEmbedded
{
    public List<MolliePaymentResponse>? Payments { get; set; }

    public List<MolliePaymentResponse>? Chargebacks { get; set; }
}
