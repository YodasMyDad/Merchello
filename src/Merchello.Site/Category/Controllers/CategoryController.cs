using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Site.Category.Models;
using Merchello.Site.Shared.Controllers;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Logging;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Infrastructure.Persistence;
using Umbraco.Extensions;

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
    ITaxService taxService)
    : BaseController(umbracoContextAccessor, databaseFactory, services, appCaches, profilingLogger,
        publishedUrlProvider)
{
    private const int PageSize = 12;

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
        var collections = model.Value<IEnumerable<ProductCollection>>("collection");
        var collection = collections?.FirstOrDefault();

        if (collection == null)
        {
            model.ViewModel = new CategoryPageViewModel
            {
                HasCollection = false
            };
            return CurrentTemplate(model);
        }

        var normalizedPage = Math.Max(1, page);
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

        // Get price bounds for the collection and normalize to clean whole-unit slider bounds
        var priceRange = await productService.GetPriceRangeForCollection(collection.Id, cancellationToken);
        var sliderMin = Math.Floor(priceRange.MinPrice);
        var sliderMax = Math.Ceiling(priceRange.MaxPrice);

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

        var hasActiveFilters = validSelectedFilterKeys.Count > 0
            || normalizedMinPrice.HasValue
            || normalizedMaxPrice.HasValue
            || !string.IsNullOrEmpty(normalizedSearch);

        var queryParameters = new ProductQueryParameters
        {
            CollectionIds = [collection.Id],
            FilterKeyGroups = filterKeyGroups.Count > 0 ? filterKeyGroups : null,
            MinPrice = normalizedMinPrice,
            MaxPrice = normalizedMaxPrice,
            Search = normalizedSearch,
            OrderBy = orderBy,
            CurrentPage = normalizedPage,
            AmountPerPage = PageSize,
            NoTracking = true,
            AvailabilityFilter = ProductAvailabilityFilter.Available
        };

        var products = await productService.QueryProducts(queryParameters, cancellationToken);

        // Clamp out-of-range page numbers cleanly when items exist
        if (normalizedPage > 1 && products.TotalPages > 0 && normalizedPage > products.TotalPages)
        {
            normalizedPage = products.TotalPages;
            queryParameters.CurrentPage = normalizedPage;
            products = await productService.QueryProducts(queryParameters, cancellationToken);
        }

        // Avoid showing a phantom default (0-1000) slider when the collection has no products at all
        var hasProductsInCollection = products.TotalItems > 0 || hasActiveFilters;

        var displayContext = await storefrontContext.GetDisplayContextAsync(cancellationToken);

        // Resolve applicable tax rate for tax-inclusive price slider display so slider labels match product cards
        var priceFilterTaxRate = 0m;
        var priceFilterHasMixedTax = false;
        if (displayContext.DisplayPricesIncTax && hasProductsInCollection)
        {
            var taxGroupIds = products.Items
                .Select(p => p.ProductRoot?.TaxGroupId ?? Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();

            // If filters currently yield 0 items, sample one product from the collection for tax-rate consistency
            if (taxGroupIds.Count == 0 && hasActiveFilters)
            {
                var samplePage = await productService.QueryProducts(new ProductQueryParameters
                {
                    CollectionIds = [collection.Id],
                    AmountPerPage = 5,
                    NoTracking = true,
                    AvailabilityFilter = ProductAvailabilityFilter.Available
                }, cancellationToken);

                taxGroupIds = samplePage.Items
                    .Select(p => p.ProductRoot?.TaxGroupId ?? Guid.Empty)
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToList();
            }

            if (taxGroupIds.Count > 0)
            {
                HashSet<decimal> applicableRates = [];
                foreach (var taxGroupId in taxGroupIds)
                {
                    var rate = await taxService.GetApplicableRateAsync(
                        taxGroupId,
                        displayContext.TaxCountryCode,
                        displayContext.TaxRegionCode,
                        cancellationToken);
                    applicableRates.Add(rate);
                }

                if (applicableRates.Count == 1)
                {
                    priceFilterTaxRate = applicableRates.First();
                }
                else if (applicableRates.Count > 1)
                {
                    priceFilterHasMixedTax = true;
                }
            }
        }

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
            PriceRangeMin = priceRange.MinPrice,
            PriceRangeMax = priceRange.MaxPrice,
            SliderMin = sliderMin,
            SliderMax = sliderMax,
            PriceFilterTaxRate = priceFilterTaxRate,
            PriceFilterHasMixedTax = priceFilterHasMixedTax,
            OrderBy = orderBy,
            CurrentPage = normalizedPage,
            PageSize = PageSize,
            DisplayContext = displayContext,
            ProductImages = productImages
        };

        return CurrentTemplate(model);
    }
}
