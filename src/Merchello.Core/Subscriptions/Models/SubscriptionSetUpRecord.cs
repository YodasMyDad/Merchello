namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// What is kept with an invoice about subscriptions that were paid but not set up.
/// </summary>
internal sealed record SubscriptionSetUpRecord
{
    /// <summary>
    /// When the first set-up was tried. Later attempts count the paid first period from here.
    /// </summary>
    public DateTime FirstAttemptUtc { get; init; }

    /// <summary>
    /// By order line.
    /// </summary>
    public Dictionary<Guid, SubscriptionSetUpLineRecord> Lines { get; init; } = [];
}
