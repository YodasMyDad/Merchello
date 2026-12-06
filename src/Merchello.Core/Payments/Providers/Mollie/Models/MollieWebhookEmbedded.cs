namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Embedded entity wrapper for Mollie Next-Gen webhook events.
/// </summary>
internal sealed class MollieWebhookEmbedded
{
    public MolliePaymentResponse? Entity { get; set; }
}
