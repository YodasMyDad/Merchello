namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// A payment link that could not be closed at the gateway.
/// </summary>
public class LivePaymentLinkDto
{
    /// <summary>
    /// The gateway's ID of the link. Send it back to confirm that it is closed.
    /// </summary>
    public string LinkId { get; init; } = string.Empty;

    /// <summary>
    /// The name of the payment provider.
    /// </summary>
    public string? ProviderName { get; init; }

    /// <summary>
    /// When closing it last failed.
    /// </summary>
    public DateTime? CloseFailedUtc { get; init; }
}
