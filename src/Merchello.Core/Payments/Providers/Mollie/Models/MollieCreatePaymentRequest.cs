namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Request payload for POST /v2/payments.
/// </summary>
internal sealed class MollieCreatePaymentRequest
{
    public required MollieAmount Amount { get; set; }

    public required string Description { get; set; }

    public required string RedirectUrl { get; set; }

    public string? CancelUrl { get; set; }

    public string? WebhookUrl { get; set; }

    public Dictionary<string, string>? Metadata { get; set; }

    public string? Method { get; set; }

    public string? CaptureMode { get; set; }

    public string? ProfileId { get; set; }

    public bool? Testmode { get; set; }

    public List<MolliePaymentLine>? Lines { get; set; }

    public MollieAddress? BillingAddress { get; set; }
}
