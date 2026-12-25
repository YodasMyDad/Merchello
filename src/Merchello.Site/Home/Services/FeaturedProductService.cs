using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Site.Home.Models;

namespace Merchello.Site.Home.Services;

/// <summary>
/// Chooses the products for the home page: best sellers first, then the rest of the catalog.
/// </summary>
public class FeaturedProductService(IReportingService reportingService, IProductService productService)
{
    public async Task<FeaturedProducts> GetAsync(int count, CancellationToken cancellationToken = default)
    {
        // Query extra rows so we can deduplicate multiple top-selling variants of the same product root
        var rawBestSellers = await reportingService.GetBestSellersAsync(
            take: count * 3,
            cancellationToken: cancellationToken);

        var featuredProducts = rawBestSellers
            .Where(p => p.AvailableForPurchase && p.CanPurchase && p.ProductRoot.IsCurrentlyPublished())
            .DistinctBy(p => p.ProductRootId)
            .Take(count)
            .ToList();

        var hasBestSellers = featuredProducts.Count > 0;

        // Backfill with available catalog products so new stores with no orders yet still showcase products
        if (featuredProducts.Count < count)
        {
            var existingRootIds = featuredProducts.Select(p => p.ProductRootId).ToHashSet();
            var catalogPage = await productService.QueryProducts(new ProductQueryParameters
            {
                CurrentPage = 1,
                AmountPerPage = count * 2,
                OrderBy = ProductOrderBy.DateCreated,
                AvailabilityFilter = ProductAvailabilityFilter.Available,
                PublishedOnly = true,
                NoTracking = true
            }, cancellationToken);

            foreach (var product in catalogPage.Items)
            {
                if (featuredProducts.Count >= count)
                {
                    break;
                }

                if (existingRootIds.Add(product.ProductRootId))
                {
                    featuredProducts.Add(product);
                }
            }
        }

        return new FeaturedProducts(featuredProducts, hasBestSellers);
    }
}
