namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Whose prices an upsell offer shows: the market, customer segments and member groups that pick the price list.
/// </summary>
internal sealed record UpsellPricingAudience(
    Guid? MarketId,
    IReadOnlyList<Guid>? CustomerSegmentIds,
    IReadOnlyList<Guid>? MemberGroupKeys,
    IReadOnlyList<string>? MemberGroupNames);
