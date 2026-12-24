namespace Merchello.Core.Payments.Services;

/// <summary>
/// A payment link at its gateway.
/// </summary>
internal sealed record PaymentLinkReference
{
    /// <summary>The gateway's ID of the link.</summary>
    public required string LinkId { get; init; }

    public string? ProviderAlias { get; init; }

    public string? ProviderDisplayName { get; init; }

    /// <summary>When Merchello last failed to close it, or null when it never tried.</summary>
    public DateTime? CloseFailedUtc { get; init; }
}
