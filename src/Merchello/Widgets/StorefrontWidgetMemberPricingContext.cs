namespace Merchello.Widgets;

/// <summary>
/// Resolved authenticated member pricing context (member groups and customer segments)
/// passed into <see cref="StorefrontWidgetPriceResolver"/> so SSR Razor pricing widgets
/// match Market, Member Group, and Segment Price Lists without redundant lookups per card.
/// </summary>
internal sealed record StorefrontWidgetMemberPricingContext(
    IReadOnlyList<Guid>? CustomerSegmentIds,
    IReadOnlyList<Guid>? MemberGroupKeys,
    IReadOnlyList<string>? MemberGroupNames);
