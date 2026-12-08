namespace Merchello.Automate.Actions.Catalog;

public sealed class RebuildProductFeedActionOutput
{
    public Guid FeedId { get; init; }
    public bool Success { get; init; }
    public int ProductItemCount { get; init; }
    public int PromotionCount { get; init; }
    public int WarningCount { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public DateTime GeneratedAtUtc { get; init; }
    public string? Error { get; init; }
}
