namespace Merchello.Core.Upsells.Models;

/// <summary>
/// A payment failure the gateway reported while a post-purchase window was open.
/// </summary>
internal sealed record PostPurchaseChargeFailure
{
    public string? ProviderAlias { get; init; }
    public string? TransactionId { get; init; }
    public decimal? Amount { get; init; }
    public DateTime ReceivedUtc { get; init; }
}
