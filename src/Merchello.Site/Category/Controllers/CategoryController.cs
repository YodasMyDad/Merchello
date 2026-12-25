using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Site.Category.Models;
using Merchello.Site.Category.Services;
using Merchello.Site.Shared.Controllers;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Logging;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Infrastructure.Persistence;

namespace Merchello.Site.Category.Controllers;

public class CategoryController(
    IUmbracoContextAccessor umbracoContextAccessor,
    IUmbracoDatabaseFactory databaseFactory,
    ServiceContext services,
    AppCaches appCaches,
    IProfilingLogger profilingLogger,
    IPublishedUrlProvider publishedUrlProvider,
    IProductService productService,
    IProductFilterService productFilterService,
    IStorefrontContextService storefrontContext,
    CategoryPriceService categoryPrices)
    : BaseController(umbracoContextAccessor, databaseFactory, services, appCaches, profilingLogger,
        publishedUrlProvider)
{
    private const int PageSize = 12;

    // Beyond this the number of products to skip no longer fits in an int
    private const int MaxPage = int.MaxValue / PageSize;

    public async Task<IActionResult> Category(
        Umbraco.Cms.Web.Common.PublishedModels.Category model,
        [FromQuery] List<Guid>? filterKeys = null,
        [FromQuery] decimal? minPrice = null,
        [FromQuery] decimal? maxPrice = null,
        [FromQuery] string? search = null,
        [FromQuery] ProductOrderBy orderBy = ProductOrderBy.PriceAsc,
        [FromQuery] int page = 1,
        CancellationToken cancellationToken = default)
    {
        var collection = model.Collection?.FirstOrDefault();

        if (collection == null)
        {
            model.ViewModel = new CategoryPageViewModel
            {
                HasCollection = false
            };
            return CurrentTemplate(model);
        }

        var normalizedPage = Math.Clamp(page, 1, MaxPage);
        var normalizedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        // Load relevant filter groups for this collection
        var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id, cancellationToken);

        // Validate selected filters against this collection's filter groups and group them for AND-across-groups / OR-within-group matching
        var selectedFilterSet = (filterKeys ?? []).ToHashSet();
        List<Guid> validSelectedFilterKeys = [];
        List<List<Guid>> filterKeyGroups = [];
        List<ActiveFilterItem> activeFilters = [];

        foreach (var group in filterGroups.OrderBy(g => g.SortOrder))
        {
            List<Guid> groupSelection = [];
            foreach (var filter in group.Filters.OrderBy(f => f.SortOrder))
            {
                if (selectedFilterSet.Contains(filter.Id))
                {
                    groupSelection.Add(filter.Id);
                    validSelectedFilterKeys.Add(filter.Id);
                    activeFilters.Add(new ActiveFilterItem
                    {
                        FilterId = filter.Id,
                        GroupName = group.Name ?? "Filter",
                        FilterName = filter.Name ?? "",
                        HexColour = filter.HexColour
                    });
                }
            }

            if (groupSelection.Count > 0)
            {
                filterKeyGroups.Add(groupSelection);
            }
        }

        var query = new ProductQueryParameters
        {
            CollectionIds = [collection.Id],
            FilterKeyGroups = filterKeyGroups.Count > 0 ? filterKeyGroups : null,
            Search = normalizedSearch,
            OrderBy = orderBy,
            CurrentPage = normalizedPage,
            AmountPerPage = PageSize,
            NoTracking = true,
            AvailabilityFilter = ProductAvailabilityFilter.Available,
            PublishedOnly = true
        };

        // Get price bounds for the collection and normalize to clean whole-unit slider bounds
        var displayContext = await storefrontContext.GetDisplayContextAsync(cancellationToken);
        query.GetShownPricesAsync = (products, ct) => categoryPrices.GetShownPricesAsync(products, displayContext, ct);
        var priceScale = await categoryPrices.GetScaleAsync(query, displayContext, cancellationToken);
        var sliderMin = Math.Floor(priceScale.Min);
        var sliderMax = Math.Ceiling(priceScale.Max);

        // Normalize and clamp incoming price filters
        decimal? normalizedMinPrice = minPrice;
        decimal? normalizedMaxPrice = maxPrice;

        if (normalizedMinPrice.HasValue && normalizedMaxPrice.HasValue && normalizedMinPrice.Value > normalizedMaxPrice.Value)
        {
            (normalizedMinPrice, normalizedMaxPrice) = (normalizedMaxPrice, normalizedMinPrice);
        }

        if (normalizedMinPrice.HasValue && normalizedMinPrice.Value <= sliderMin)
        {
            normalizedMinPrice = null;
        }
        else if (normalizedMinPrice.HasValue && normalizedMinPrice.Value > sliderMax)
        {
            normalizedMinPrice = sliderMax;
        }

        if (normalizedMaxPrice.HasValue && normalizedMaxPrice.Value >= sliderMax)
        {
            normalizedMaxPrice = null;
        }
        else if (normalizedMaxPrice.HasValue && normalizedMaxPrice.Value < sliderMin)
        {
            normalizedMaxPrice = sliderMin;
        }

        var hasPriceFilter = normalizedMinPrice.HasValue || normalizedMaxPrice.HasValue;
        var hasActiveFilters = validSelectedFilterKeys.Count > 0
            || hasPriceFilter
            || !string.IsNullOrEmpty(normalizedSearch);

        PaginatedList<Product> products;
        if (hasPriceFilter)
        {
            // Shoppers choose from the prices on the cards, and the database does not know those: tax, currency
            // and price lists come on top. So find the matching products first, then load the ones of this page.
            var matches = await categoryPrices.FindByShownPriceAsync(
                query, priceScale, normalizedMinPrice, normalizedMaxPrice, displayContext, cancellationToken);
            normalizedPage = Math.Min(normalizedPage, Math.Max(1, (int)Math.Ceiling(matches.Count / (double)PageSize)));
            var pageIds = matches.Skip((normalizedPage - 1) * PageSize).Take(PageSize).ToList();
            var pageItems = pageIds.Count > 0
                ? (await productService.QueryProducts(new ProductQueryParameters
                {
                    ProductIds = pageIds,
                    AllVariants = true,
                    AmountPerPage = PageSize,
                    NoTracking = true
                }, cancellationToken)).Items
                : [];
            products = new PaginatedList<Product>(
                pageItems.OrderBy(p => pageIds.IndexOf(p.Id)).ToList(), matches.Count, normalizedPage, PageSize);
        }
        else
        {
            products = await productService.QueryProducts(query, cancellationToken);

            // Clamp out-of-range page numbers cleanly when items exist
            if (normalizedPage > 1 && products.TotalPages > 0 && normalizedPage > products.TotalPages)
            {
                normalizedPage = query.CurrentPage = products.TotalPages;
                products = await productService.QueryProducts(query, cancellationToken);
            }
        }

        // Avoid showing a phantom default (0-1000) slider when the collection has no products at all
        var hasProductsInCollection = products.TotalItems > 0 || hasActiveFilters;

        var productImages = products.Items.Any()
            ? await productService.GetProductImagesAsync(products.Items.Select(p => p.Id), cancellationToken)
            : [];

        model.ViewModel = new CategoryPageViewModel
        {
            Products = products,
            FilterGroups = filterGroups,
            SelectedFilterKeys = validSelectedFilterKeys,
            ActiveFilters = activeFilters,
            CollectionId = collection.Id,
            CollectionName = collection.Name,
            Search = normalizedSearch,
            HasCollection = true,
            HasProductsInCollection = hasProductsInCollection,
            HasActiveFilters = hasActiveFilters,
            MinPrice = normalizedMinPrice,
            MaxPrice = normalizedMaxPrice,
            PriceRangeMin = priceScale.Min,
            PriceRangeMax = priceScale.Max,
            SliderMin = sliderMin,
            SliderMax = sliderMax,
            PriceFilterTaxRate = priceScale.TaxRate,
            PriceFilterHomeTaxRate = priceScale.HomeTaxRate,
            OrderBy = orderBy,
            CurrentPage = normalizedPage,
            PageSize = PageSize,
            DisplayContext = displayContext,
            ProductImages = productImages
        };

        return CurrentTemplate(model);
    }
}
