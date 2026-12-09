namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Request payload for POST /v2/payments/{id}/captures.
/// </summary>
internal sealed class MollieCreateCaptureRequest
{
    public MollieAmount? Amount { get; set; }

    public string? Description { get; set; }

    public bool? Testmode { get; set; }
}
