using Merchello.Core.ProductFeeds.Models;

namespace Merchello.Core.ProductFeeds.Services.Interfaces;

/// <summary>
/// Optional contract for <see cref="IProductFeedValueResolver"/> implementations that benefit from
/// loading aggregated data once per feed generation run instead of querying per product.
/// </summary>
public interface IProductFeedPreloadableResolver : IProductFeedValueResolver
{
    /// <summary>
    /// Called once per feed generation run before products are enumerated, only when this resolver is
    /// configured on at least one custom label or custom field for the feed.
    /// Store precomputed lookup structures in <see cref="ProductFeedRunContext.State"/>.
    /// </summary>
    Task PreloadAsync(
        ProductFeedRunContext runContext,
        IReadOnlyCollection<IReadOnlyDictionary<string, string>> configuredArgSets,
        CancellationToken cancellationToken = default);
}
