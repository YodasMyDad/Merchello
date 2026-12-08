namespace Merchello.Automate.Actions.Catalog;

/// <summary>
/// Safe metadata output from <see cref="RegenerateDownloadLinksAction"/>.
/// Excludes signed HMAC download tokens and raw URLs so secret links are not stored in Automate run history.
/// </summary>
public sealed class RegenerateDownloadLinksActionOutput
{
    public Guid InvoiceId { get; init; }
    public int LinkCount { get; init; }
    public IReadOnlyList<string> FileNames { get; init; } = [];
    public DateTime? EarliestExpiryUtc { get; init; }
}
