namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Resources embedded in GET /v2/payments/{id} when requested through the embed query parameter.
/// </summary>
internal sealed class MolliePaymentEmbedded
{
    public List<MollieRefundResponse>? Refunds { get; set; }
}
