namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// The last known state of one order line that has no subscription yet.
/// </summary>
internal sealed record SubscriptionSetUpLineRecord
{
    public SubscriptionSetUpStatus Status { get; init; }

    /// <summary>
    /// For staff only.
    /// </summary>
    public string? Message { get; init; }

    public string? ProviderAlias { get; init; }

    public DateTime DateUtc { get; init; }

    public int Attempt { get; init; } = 1;

    /// <summary>
    /// Whether the provider recognises the same request.
    /// </summary>
    public bool IsRetrySafe { get; init; }
}
