namespace Merchello.Core.Payments.Models;

/// <summary>
/// A payment link that Merchello could not close at the gateway, so the customer can still pay with it.
/// </summary>
public class LivePaymentLink
{
    /// <summary>The gateway's ID of the link.</summary>
    public required string LinkId { get; init; }

    /// <summary>The name of the payment provider.</summary>
    public string? ProviderName { get; init; }

    /// <summary>When Merchello last tried to close it.</summary>
    public DateTime? CloseFailedUtc { get; init; }
}
