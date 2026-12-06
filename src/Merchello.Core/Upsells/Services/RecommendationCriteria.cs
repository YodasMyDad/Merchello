using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Upsells.Services;

internal sealed record RecommendationCriteria(
    string Key,
    UpsellRecommendationType Type,
    List<Guid> Ids,
    UpsellSortBy SortBy,
    bool RequiresAllVariants,
    int MaxProducts = 4);
