using Merchello.Core.Products.Models;

namespace Merchello.Core.ProductFeeds.Models;

public class ProductFeedResolverContext
{
    public Product Product { get; set; } = null!;
    public ProductRoot ProductRoot { get; set; } = null!;
    public ProductFeed Feed { get; set; } = null!;

    /// <summary>
    /// Optional run-level context shared across all products in a single feed generation run.
    /// Preloadable resolvers store aggregated lookup tables here to avoid per-product database queries.
    /// </summary>
    public ProductFeedRunContext? RunContext { get; set; }

    /// <summary>
    /// The price that the feed shows for this variant, after Markets and price lists. Null when the resolver runs
    /// outside a feed: use the price of the variant then.
    /// </summary>
    public ProductFeedResolvedPrice? Price { get; set; }
}