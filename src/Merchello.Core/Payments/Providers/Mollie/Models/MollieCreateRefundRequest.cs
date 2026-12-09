namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Request payload for POST /v2/payments/{id}/refunds.
/// </summary>
internal sealed class MollieCreateRefundRequest
{
    public required MollieAmount Amount { get; set; }

    public string? Description { get; set; }

    public Dictionary<string, string>? Metadata { get; set; }

    public bool? Testmode { get; set; }
}
