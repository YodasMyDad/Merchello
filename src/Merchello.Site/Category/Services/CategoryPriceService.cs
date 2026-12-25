using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Site.Category.Factories;
using Merchello.Site.Category.Models;
using Merchello.Widgets;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Site.Category.Services;

/// <summary>
/// Keeps the price slider of a category page in step with the prices on its product cards.
/// </summary>
public class CategoryPriceService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext storeContext,
    IMerchelloMultiStoreService multiStoreService,
    IProductService productService,
    ITaxService taxService,
    ICurrencyService currencyService,
    IMarketService marketService,
    IPriceResolutionService priceResolutionService,
    ICheckoutMemberService checkoutMemberService,
    ICustomerSegmentService customerSegmentService,
    ICustomerService customerService)
{
    // This service lives as long as the request, and a page often needs the same products for the scale and the filter
    private readonly Dictionary<string, List<CategoryProduct>> _loaded = [];

    /// <summary>
    /// Works out the scale from the whole collection, so it stays the same on every page, for every search and for
    /// every chosen price. Option filters can put dearer or cheaper variants on the cards: the scale then grows with them.
    /// </summary>
    public async Task<CategoryPriceScale> GetScaleAsync(
        ProductQueryParameters query,
        StorefrontDisplayContext displayContext,
        CancellationToken cancellationToken = default)
    {
        var collectionId = query.CollectionIds!.Single();

        // Most shops have one tax rate for a location and one price per product. Then the price range is enough.
        // Otherwise it matters which products are in the collection.
        HashSet<(decimal TaxRate, decimal? HomeTaxRate)> rates = [];
        if (displayContext.DisplayPricesIncTax)
        {
            var allTaxGroups = await taxService.GetTaxGroups(cancellationToken);
            rates = await GetRatesAsync(allTaxGroups.Select(g => g.Id), displayContext, cancellationToken);
        }

        List<CategoryProduct> products = [];
        if (rates.Count > 1 || await HasPricesPerShopperAsync(displayContext, cancellationToken))
        {
            products = await LoadAsync(new ProductQueryParameters { CollectionIds = [collectionId] }, cancellationToken);
            if (products.Count > 0 && displayContext.DisplayPricesIncTax)
            {
                rates = await GetRatesAsync(
                    products.Select(p => p.TaxGroupId).Distinct(), displayContext, cancellationToken);
            }
        }

        // With mixed rates no single one fits, so tax stays inside the prices on the scale
        var (taxRate, homeTaxRate) = rates.Count == 1 ? rates.First() : (0m, null);
        var multiplier = displayContext.GetCatalogPriceDisplayMultiplier(taxRate, false, homeTaxRate);
        var followsCards = products.Count > 0;

        async Task<List<decimal>> GetPricesAsync(List<CategoryProduct> cards) => followsCards
            ? (await GetShownPricesAsync(cards, displayContext, cancellationToken)).Values.Select(p => p / multiplier).ToList()
            : cards.Select(p => p.Price).ToList();

        List<decimal> prices;
        if (followsCards)
        {
            prices = await GetPricesAsync(products);
        }
        else
        {
            var (min, max) = await productService.GetPriceRangeForCollection(collectionId, cancellationToken);
            prices = [min, max];
        }

        if (query.FilterKeyGroups is { Count: > 0 })
        {
            prices.AddRange(await GetPricesAsync(await LoadAsync(
                new ProductQueryParameters { CollectionIds = [collectionId], FilterKeyGroups = query.FilterKeyGroups },
                cancellationToken)));
        }

        return new CategoryPriceScale(prices.Min(), prices.Max(), taxRate, homeTaxRate);
    }

    /// <summary>
    /// Finds the products whose card shows a price within the chosen part of the scale, in the order of the query up to
    /// the end of its page.
    /// </summary>
    public async Task<List<Guid>> FindByShownPriceAsync(
        ProductQueryParameters query,
        CategoryPriceScale scale,
        decimal? min,
        decimal? max,
        StorefrontDisplayContext displayContext,
        CancellationToken cancellationToken = default)
    {
        var products = await LoadAsync(query, cancellationToken);
        var shownPrices = await GetShownPricesAsync(products, displayContext, cancellationToken);

        // The same sum as the slider makes for the figures next to its thumbs
        var multiplier = displayContext.GetCatalogPriceDisplayMultiplier(scale.TaxRate, false, scale.HomeTaxRate);
        decimal? ToShownPrice(decimal? value) => value.HasValue
            ? Math.Round(value.Value * multiplier, displayContext.DecimalPlaces, MidpointRounding.AwayFromZero)
            : null;
        var shownMin = ToShownPrice(min) ?? decimal.MinValue;
        var shownMax = ToShownPrice(max) ?? decimal.MaxValue;

        var matches = products.Where(p => shownPrices[p.Id] >= shownMin && shownPrices[p.Id] <= shownMax);
        var ordered = query.OrderBy switch
        {
            ProductOrderBy.PriceAsc => matches.OrderBy(p => shownPrices[p.Id]),
            ProductOrderBy.PriceDesc => matches.OrderByDescending(p => shownPrices[p.Id]),
            ProductOrderBy.DateCreated => matches.OrderByDescending(p => p.DateCreated),
            ProductOrderBy.DateUpdated => matches.OrderByDescending(p => p.DateUpdated),
            ProductOrderBy.ProductRootDesc => matches.Reverse(),
            _ => matches // by name, as loaded
        };

        return query.OrderBy == ProductOrderBy.Popularity
            ? await OrderByPopularityAsync(query, matches.OrderBy(p => p.Price).Select(p => p.Id).ToList(), cancellationToken)
            : ordered.Select(p => p.Id).ToList();
    }

    /// <summary>
    /// The prices on the cards of these products, for <see cref="ProductQueryParameters.GetShownPricesAsync"/>. The page
    /// then has the same order with and without a chosen price.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, decimal>> GetShownPricesAsync(
        IReadOnlyCollection<Product> products,
        StorefrontDisplayContext displayContext,
        CancellationToken cancellationToken = default) =>
        await GetShownPricesAsync(
            products.Select(p => new CategoryProduct(
                p.Id, p.ProductRootId, p.ProductRoot.TaxGroupId, p.Price, p.DateCreated, p.DateUpdated)).ToList(),
            displayContext,
            cancellationToken);

    /// <summary>
    /// Loads the cards of a query: one per product, by name. Only looks at the collection, option filters and search.
    /// Keep the conditions the same as in <see cref="IProductService.QueryProducts"/>, which fills the page.
    /// </summary>
    private async Task<List<CategoryProduct>> LoadAsync(ProductQueryParameters query, CancellationToken cancellationToken)
    {
        var collectionId = query.CollectionIds!.Single();
        var filterKeyGroups = query.FilterKeyGroups ?? [];
        var search = query.Search?.ToLower();
        var key = $"{collectionId}|{string.Join('|', filterKeyGroups.Select(g => string.Join(',', g)))}|{search}";
        if (_loaded.TryGetValue(key, out var loaded))
        {
            return loaded;
        }

        // Checked in memory: as a list of ids in the query it could be very long
        var allowedRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWithContextAsync(async db =>
        {
            var nowUtc = DateTime.UtcNow;
            var products = db.Products
                .AsNoTracking()
                .Where(p => p.ProductRoot.Collections.Any(c => c.Id == collectionId))
                .Where(p => p.AvailableForPurchase && p.CanPurchase)
                .Where(p => p.ProductRoot.Status == ProductStatus.Active &&
                            (p.ProductRoot.PublishAtUtc == null || p.ProductRoot.PublishAtUtc <= nowUtc) &&
                            (p.ProductRoot.UnpublishAtUtc == null || p.ProductRoot.UnpublishAtUtc > nowUtc));

            foreach (var filterKeys in filterKeyGroups)
            {
                products = products.Where(p => p.Filters.Any(f => filterKeys.Contains(f.Id)));
            }

            if (filterKeyGroups.Count == 0)
            {
                products = products.Where(p => p.Default);
            }

            if (!string.IsNullOrEmpty(search))
            {
                products = products.Where(p =>
                    (p.ProductRoot.RootName != null && p.ProductRoot.RootName.ToLower().Contains(search)) ||
                    (p.Sku != null && p.Sku.ToLower().Contains(search)) ||
                    (p.ProductRoot.Vendor != null && p.ProductRoot.Vendor.ToLower().Contains(search)));
            }

            return await products
                .OrderBy(p => p.ProductRoot.RootName)
                .ThenByDescending(p => p.Default)
                .ThenBy(p => p.Id)
                .Select(p => new
                {
                    p.Id,
                    p.ProductRootId,
                    p.ProductRoot.TaxGroupId,
                    p.Price,
                    p.OnSale,
                    p.PreviousPrice,
                    p.SaleStartUtc,
                    p.SaleEndUtc,
                    p.DateCreated,
                    p.DateUpdated
                })
                .ToListAsync(cancellationToken);
        });
        scope.Complete();

        return _loaded[key] = rows
            .Where(p => allowedRootIds == null || allowedRootIds.Contains(p.ProductRootId))
            // With option filters several variants of a product can match, and only the first gets the card
            .DistinctBy(p => filterKeyGroups.Count > 0 ? p.ProductRootId : p.Id)
            .Select(p => new CategoryProduct(
                p.Id,
                p.ProductRootId,
                p.TaxGroupId,
                ProductSalePricingExtensions.GetEffectiveSalePricing(
                    p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc).EffectivePrice,
                p.DateCreated,
                p.DateUpdated))
            .ToList();
    }

    /// <summary>
    /// Only the product service knows what sells well. It hands out whole products, so ask for a part at a time, and stop
    /// at the end of the page of the query: the products after it are only counted, not put in order.
    /// </summary>
    private async Task<List<Guid>> OrderByPopularityAsync(
        ProductQueryParameters query, List<Guid> matches, CancellationToken cancellationToken)
    {
        const int partSize = 500;
        var needed = Math.Min(query.CurrentPage * query.AmountPerPage, matches.Count);
        var left = matches.ToHashSet();
        List<Guid> ordered = [];
        for (var part = 1; ordered.Count < needed; part++)
        {
            var page = await productService.QueryProducts(new ProductQueryParameters
            {
                CollectionIds = query.CollectionIds,
                FilterKeyGroups = query.FilterKeyGroups,
                Search = query.Search,
                OrderBy = ProductOrderBy.Popularity,
                AvailabilityFilter = ProductAvailabilityFilter.Available,
                PublishedOnly = true,
                CurrentPage = part,
                AmountPerPage = partSize
            }, cancellationToken);
            ordered.AddRange(page.Items.Select(p => p.Id).Where(left.Remove));
            if (part >= page.TotalPages)
            {
                break;
            }
        }

        ordered.AddRange(matches.Where(left.Contains));
        return ordered;
    }

    /// <summary>The different tax rates of these tax groups, each with the home rate that it replaces.</summary>
    private async Task<HashSet<(decimal TaxRate, decimal? HomeTaxRate)>> GetRatesAsync(
        IEnumerable<Guid> taxGroupIds,
        StorefrontDisplayContext displayContext,
        CancellationToken cancellationToken)
    {
        HashSet<(decimal TaxRate, decimal? HomeTaxRate)> rates = [];
        foreach (var taxGroupId in taxGroupIds)
        {
            var taxRate = await taxService.GetApplicableRateAsync(
                taxGroupId,
                displayContext.TaxCountryCode,
                displayContext.TaxRegionCode,
                cancellationToken);
            var homeTaxRate = displayContext.CatalogPricesIncludeTax
                ? await displayContext.GetCrossBorderHomeTaxRateAsync(taxGroupId, taxService, cancellationToken)
                : null;
            rates.Add((taxRate, homeTaxRate));
        }

        return rates;
    }

    /// <summary>True when a market or a price list of this member may change prices.</summary>
    private async Task<bool> HasPricesPerShopperAsync(
        StorefrontDisplayContext displayContext, CancellationToken cancellationToken) =>
        await marketService.ResolveMarketForCountryAsync(displayContext.TaxCountryCode, cancellationToken) != null ||
        await GetMemberContextAsync(cancellationToken) != null;

    private Task<StorefrontWidgetMemberPricingContext?> GetMemberContextAsync(CancellationToken cancellationToken) =>
        StorefrontWidgetPriceResolver.ResolveMemberContextAsync(
            checkoutMemberService, customerSegmentService, customerService, cancellationToken);

    /// <summary>Asks the resolver that also prices the product cards, price lists of markets and members included.</summary>
    private async Task<Dictionary<Guid, decimal>> GetShownPricesAsync(
        List<CategoryProduct> products,
        StorefrontDisplayContext displayContext,
        CancellationToken cancellationToken)
    {
        // Without prices per shopper, products with the same price and tax group show the same price: ask once
        var perShopper = await HasPricesPerShopperAsync(displayContext, cancellationToken);
        var groups = products
            .GroupBy(p => (p.TaxGroupId, p.Price, ProductId: perShopper ? p.Id : Guid.Empty))
            .Select(g => g.ToList())
            .ToList();

        var prices = await StorefrontWidgetPriceResolver.ResolveDisplayPricesWithTiersBatchAsync(
            groups.Select(g => CategoryProductFactory.CreateForPricing(g[0])).ToList(),
            displayContext,
            taxService,
            currencyService,
            priceResolutionService,
            await GetMemberContextAsync(cancellationToken),
            new Dictionary<Guid, decimal>(),
            cancellationToken);
        return groups
            .SelectMany(g => g.Select(p => (p.Id, prices[g[0].Id].DisplayPrice.Amount)))
            .ToDictionary(p => p.Id, p => p.Amount);
    }
}
