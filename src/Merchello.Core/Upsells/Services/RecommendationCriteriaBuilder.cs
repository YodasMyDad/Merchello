using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Upsells.Services;

internal sealed class RecommendationCriteriaBuilder(UpsellRecommendationType type, List<Guid> ids)
{
    public UpsellRecommendationType Type { get; } = type;
    public List<Guid> Ids { get; } = ids;
    public bool RequiresPopularity { get; set; }
    public int MaxProducts { get; set; }
}
