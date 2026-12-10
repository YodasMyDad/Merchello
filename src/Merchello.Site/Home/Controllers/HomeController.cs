using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Site.Home.Models;
using Merchello.Site.Shared.Controllers;
using Merchello.Site.Shared.Services;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Logging;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Infrastructure.Persistence;
using Umbraco.Extensions;

namespace Merchello.Site.Home.Controllers;

public class HomeController(
    IUmbracoContextAccessor umbracoContextAccessor,
    IUmbracoDatabaseFactory databaseFactory,
    ServiceContext services,
    AppCaches appCaches,
    IProfilingLogger profilingLogger,
    IPublishedUrlProvider publishedUrlProvider,
    IReportingService reportingService,
    IProductService productService,
    IProductCollectionService productCollectionService,
    IStorefrontContextService storefrontContext,
    IDocumentUrlService documentUrlService)
    : BaseController(umbracoContextAccessor, databaseFactory, services, appCaches, profilingLogger,
        publishedUrlProvider)
{
    private const int FeaturedProductCount = 8;

    public async Task<IActionResult> Home(
        Umbraco.Cms.Web.Common.PublishedModels.Home model,
        CancellationToken cancellationToken = default)
    {
        // Query extra rows so we can deduplicate multiple top-selling variants of the same product root
        var rawBestSellers = await reportingService.GetBestSellersAsync(
            take: FeaturedProductCount * 3,
            cancellationToken: cancellationToken);

        var featuredProducts = rawBestSellers
            .Where(p => p.AvailableForPurchase && p.CanPurchase)
            .DistinctBy(p => p.ProductRootId)
            .Take(FeaturedProductCount)
            .ToList();

        model.HasBestSellerData = featuredProducts.Count > 0;

        // Backfill with available catalog products so new stores with no orders yet still showcase products
        if (featuredProducts.Count < FeaturedProductCount)
        {
            var existingRootIds = featuredProducts.Select(p => p.ProductRootId).ToHashSet();
            var catalogPage = await productService.QueryProducts(new ProductQueryParameters
            {
                CurrentPage = 1,
                AmountPerPage = FeaturedProductCount * 2,
                OrderBy = ProductOrderBy.DateCreated,
                AvailabilityFilter = ProductAvailabilityFilter.Available,
                NoTracking = true
            }, cancellationToken);

            foreach (var product in catalogPage.Items)
            {
                if (featuredProducts.Count >= FeaturedProductCount)
                {
                    break;
                }

                if (existingRootIds.Add(product.ProductRootId))
                {
                    featuredProducts.Add(product);
                }
            }
        }

        model.BestSellers = featuredProducts;
        model.DisplayContext = await storefrontContext.GetDisplayContextAsync(cancellationToken);
        model.ProductImages = featuredProducts.Count > 0
            ? await productService.GetProductImagesAsync(featuredProducts.Select(p => p.Id), cancellationToken)
            : [];

        // Build category cards from Umbraco content nodes paired with live collection product counts
        var collectionsWithCounts = await productCollectionService.GetProductCollectionsWithCounts(cancellationToken);
        var countsById = collectionsWithCounts.ToDictionary(c => c.Id, c => c.ProductCount);

        var root = model.Parent() ?? model.Root();
        var categoryNodes = root?.Children()
            .Where(x => x.ContentType.Alias == "category")
            .ToList() ?? [];

        model.FeaturedCategories = categoryNodes
            .Select(node =>
            {
                var collection = node.Value<IEnumerable<ProductCollection>>("collection")?.FirstOrDefault();
                var count = collection != null && countsById.TryGetValue(collection.Id, out var c) ? c : 0;
                var url = node.Url();
                var urlSegment = documentUrlService.GetUrlSegment(
                        node.Key,
                        System.Globalization.CultureInfo.CurrentUICulture.Name,
                        isDraft: false)
                    ?? url.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
                return new HomeCategoryCard
                {
                    Name = node.Name,
                    Url = url,
                    Description = node.Value<string>("metaDescription"),
                    ProductCount = count,
                    ImageUrl = StarterProductImageCatalog.GetCategoryImagePath(urlSegment, node.Name),
                    AccentKey = urlSegment
                };
            })
            .ToList();

        return CurrentTemplate(model);
    }
}
