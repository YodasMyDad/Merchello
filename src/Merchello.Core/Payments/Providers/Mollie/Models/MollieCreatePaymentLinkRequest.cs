namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Request payload for POST /v2/payment-links.
/// </summary>
internal sealed class MollieCreatePaymentLinkRequest
{
    public required string Description { get; set; }

    public required MollieAmount Amount { get; set; }

    public string? RedirectUrl { get; set; }

    public string? WebhookUrl { get; set; }

    public string? ProfileId { get; set; }

    public bool? Testmode { get; set; }
}
