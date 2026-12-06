using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Upsells.Services;

internal sealed class RecommendationCriteriaBuilder(
    string key,
    UpsellRecommendationType type,
    List<Guid> ids,
    UpsellSortBy sortBy,
    bool requiresAllVariants)
{
    public string Key { get; } = key;
    public UpsellRecommendationType Type { get; } = type;
    public List<Guid> Ids { get; } = ids;
    public UpsellSortBy SortBy { get; } = sortBy;
    public bool RequiresAllVariants { get; } = requiresAllVariants;
    public int MaxProducts { get; set; }
}
