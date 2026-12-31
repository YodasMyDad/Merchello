using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Services;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Services;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders a responsive server-side product grid from an explicit product list,
/// a collection (by ID or slug), best sellers, or catalog query.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ProductGrid.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloProductGrid")]
public class MerchelloProductGridViewComponent(
    IProductService productService,
    IStorefrontContextService storefrontContext,
    ITaxService taxService,
    ICurrencyService currencyService,
    IStorefrontCatalogService? storefrontCatalogService = null,
    IReportingService? reportingService = null,
    IPublishedMediaCache? mediaCache = null,
    IMediaService? mediaService = null,
    MediaUrlGeneratorCollection? mediaUrlGenerators = null,
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null,
    IPriceResolutionService? priceResolutionService = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICheckoutMemberService? checkoutMemberService = null,
    ICustomerSegmentService? customerSegmentService = null,
    ICustomerService? customerService = null,
    ISellingPlanService? sellingPlanService = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public async Task<IViewComponentResult> InvokeAsync(
        IEnumerable<Product>? products = null,
        Guid? collectionId = null,
        string? collectionSlug = null,
        bool bestSellers = false,
        int take = 8,
        int columns = 4,
        ProductOrderBy orderBy = ProductOrderBy.DateCreated,
        StorefrontDisplayContext? displayContext = null,
        Dictionary<Guid, string>? preloadedImages = null,
        Func<Product, string?>? fallbackImageResolver = null,
        string headingTag = "h3",
        bool preferVariantUrl = false,
        bool showAddToCart = false,
        bool openCartOnAdd = true,
        bool showTaxNote = true,
        string? emptyMessage = null,
        string? cardViewName = null,
        string? cssClass = null,
        string? viewName = null)
    {
        var ct = RequestAborted;
        var limit = Math.Clamp(take, 1, 48);
        var hasExplicitProducts = products != null;
        var resolvedContext = displayContext ?? await storefrontContext.GetDisplayContextAsync(ct);
        var resolvedProducts = products?.ToList() ?? await LoadProductsAsync(collectionId, collectionSlug, bestSellers, limit, orderBy, resolvedContext, ct);

        if (hasExplicitProducts && showAddToCart && resolvedProducts.Count > 0)
        {
            resolvedProducts = await HydrateMissingSiblingVariantsAsync(resolvedProducts, ct);
        }

        Dictionary<Guid, string?> imageMap;
        if (preloadedImages != null)
        {
            imageMap = preloadedImages.ToDictionary(kvp => kvp.Key, kvp => (string?)kvp.Value);
        }
        else if (resolvedProducts.Count > 0)
        {
            imageMap = await productService.GetProductImagesAsync(resolvedProducts.Select(p => p.Id), ct);
        }
        else
        {
            imageMap = [];
        }

        var memberContext = priceResolutionService != null && resolvedProducts.Count > 0
            ? await StorefrontWidgetPriceResolver.ResolveMemberContextAsync(
                checkoutMemberService,
                customerSegmentService,
                customerService,
                ct)
            : null;
        var taxRateCache = new Dictionary<Guid, decimal>();

        var pathPrefix = ResolvePathPrefix();
        var resolvedStoreKey = ResolveStoreKey();
        var normalizedHeadingTag = headingTag is "h2" or "h3" or "h4" ? headingTag : "h3";

        Dictionary<Guid, List<Merchello.Core.Subscriptions.Dtos.SellingPlanGroupDto>> sellingPlansByRoot = [];
        if (sellingPlanService != null && resolvedProducts.Count > 0)
        {
            var rootIds = resolvedProducts
                .Select(p => p.ProductRootId)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();
            if (rootIds.Count > 0)
            {
                sellingPlansByRoot = await sellingPlanService.GetActiveGroupsForProductRootsBatchAsync(rootIds, ct);
            }
        }

        var cards = new List<MerchelloProductCardViewModel>(resolvedProducts.Count);
        var productsWithRequiredOptions = new HashSet<Guid>();

        foreach (var product in resolvedProducts)
        {
            imageMap.TryGetValue(product.Id, out var rawImage);
            var imageUrl = StorefrontMediaUrlResolver.Resolve(
                rawImage,
                mediaCache,
                mediaService,
                mediaUrlGenerators,
                width: 600,
                height: 600);

            if (string.IsNullOrEmpty(imageUrl) && fallbackImageResolver != null)
            {
                imageUrl = StorefrontMediaUrlResolver.Resolve(
                    fallbackImageResolver(product),
                    mediaCache,
                    mediaService,
                    mediaUrlGenerators,
                    width: 600,
                    height: 600);
            }

            var displayPrice = await StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync(
                product,
                resolvedContext,
                taxService,
                currencyService,
                priceResolutionService,
                memberContext,
                taxRateCache,
                ct);
            var formattedPrice = currencyService.FormatWithSymbol(
                displayPrice.Amount,
                displayPrice.CurrencySymbol,
                displayPrice.DecimalPlaces);
            var formattedCompareAt = displayPrice.CompareAtAmount.HasValue
                ? currencyService.FormatWithSymbol(
                    displayPrice.CompareAtAmount.Value,
                    displayPrice.CurrencySymbol,
                    displayPrice.DecimalPlaces)
                : null;

            int? discountPercentage = null;
            if (displayPrice.CompareAtAmount is decimal compareAt && compareAt > displayPrice.Amount && compareAt > 0)
            {
                var pct = (int)Math.Round((1m - (displayPrice.Amount / compareAt)) * 100m, MidpointRounding.AwayFromZero);
                if (pct > 0)
                {
                    discountPercentage = pct;
                }
            }

            var productUrl = BuildProductUrl(
                pathPrefix,
                product.ProductRoot?.RootUrl,
                preferVariantUrl && !product.Default && !string.IsNullOrEmpty(product.Url) ? product.Url : null,
                product.Id);

            var isOnSale = product.GetEffectiveSalePricing().IsOnSale ||
                (displayPrice.CompareAtAmount is decimal cmp && cmp > displayPrice.Amount);
            var requiresSellingPlan =
                sellingPlansByRoot.TryGetValue(product.ProductRootId, out var rootGroups) &&
                rootGroups.Count > 0 &&
                rootGroups.All(g => !g.AllowOneTimePurchase);

            if (MerchelloProductCardViewComponent.HasRequiredOptions(product))
            {
                productsWithRequiredOptions.Add(product.Id);
            }

            cards.Add(new MerchelloProductCardViewModel
            {
                ProductId = product.Id,
                ProductRootId = product.ProductRootId,
                Name = product.ProductRoot?.RootName ?? product.Name ?? "Product",
                Sku = product.Sku,
                ProductTypeName = product.ProductRoot?.ProductType?.Name,
                IsDigitalProduct = product.ProductRoot?.IsDigitalProduct ?? false,
                IsSubscriptionProduct = (product.ProductRoot?.IsSubscriptionProduct ?? false) || requiresSellingPlan,
                RequiresSellingPlan = requiresSellingPlan,
                IsBundle = product.IsBundle,
                OnSale = isOnSale,
                CanPurchase = product.AvailableForPurchase && product.CanPurchase,
                HasMultipleVariants = (product.ProductRoot?.Products?.Count ?? 0) > 1,
                DiscountPercentage = discountPercentage,
                ImageUrl = imageUrl,
                ProductUrl = productUrl,
                HeadingTag = normalizedHeadingTag,
                DisplayPrice = displayPrice,
                FormattedPrice = formattedPrice,
                FormattedCompareAtPrice = formattedCompareAt,
                ShowTaxNote = showTaxNote,
                ShowAddToCart = showAddToCart,
                OpenCartOnAdd = openCartOnAdd,
                StoreKey = resolvedStoreKey
            });
        }

        var resolvedCardView = ResolveWidgetViewPath("ProductCard", cardViewName);

        var model = new MerchelloProductGridViewModel
        {
            Products = cards,
            Columns = Math.Clamp(columns, 1, 6),
            EmptyMessage = emptyMessage,
            CardViewName = resolvedCardView,
            CssClass = cssClass
        };

        ViewData["ProductsWithRequiredOptions"] = productsWithRequiredOptions;

        return View(ResolveWidgetViewPath("ProductGrid", viewName), model);
    }

    private async Task<List<Product>> LoadProductsAsync(
        Guid? collectionId,
        string? collectionSlug,
        bool bestSellers,
        int limit,
        ProductOrderBy orderBy,
        StorefrontDisplayContext displayContext,
        CancellationToken ct)
    {
        var getShownPrices = orderBy is ProductOrderBy.PriceAsc or ProductOrderBy.PriceDesc
            ? StorefrontWidgetPriceResolver.CreateShownPriceLookup(
                displayContext,
                taxService,
                currencyService,
                priceResolutionService,
                priceResolutionService != null
                    ? await StorefrontWidgetPriceResolver.ResolveMemberContextAsync(
                        checkoutMemberService, customerSegmentService, customerService, ct)
                    : null)
            : null;

        if (bestSellers && reportingService != null)
        {
            var nowUtc = DateTime.UtcNow;
            HashSet<Guid>? allowedProductIds = null;
            if (multiStoreService != null &&
                StoreContext != null &&
                !StoreContext.IsAllStoresScope &&
                StoreContext.CurrentStoreId != Guid.Empty)
            {
                allowedProductIds = await multiStoreService.GetAllowedProductRootIdsAsync(StoreContext.CurrentStoreId, ct);
                if (allowedProductIds is { Count: 0 })
                {
                    return [];
                }
            }

            var rawBestSellers = await reportingService.GetBestSellersAsync(take: limit * 3, cancellationToken: ct);
            var deduplicated = rawBestSellers
                .Where(p => p.AvailableForPurchase &&
                            p.CanPurchase &&
                            p.ProductRoot is { Status: ProductStatus.Active } root &&
                            (root.PublishAtUtc == null || root.PublishAtUtc <= nowUtc) &&
                            (root.UnpublishAtUtc == null || root.UnpublishAtUtc > nowUtc) &&
                            (allowedProductIds == null || allowedProductIds.Contains(p.ProductRootId)))
                .DistinctBy(p => p.ProductRootId)
                .Take(limit)
                .ToList();

            // Batch-hydrate best-sellers so ProductRoot.Products (sibling variants) and ProductRoot.ProductType are populated.
            if (deduplicated.Count > 0)
            {
                deduplicated = await HydrateBestSellerProductsAsync(deduplicated, ct);
            }

            if (deduplicated.Count >= limit)
            {
                return deduplicated;
            }

            var seenRoots = deduplicated.Select(p => p.ProductRootId).ToHashSet();
            var backfill = await productService.QueryProducts(new ProductQueryParameters
            {
                CurrentPage = 1,
                AmountPerPage = limit * 2,
                OrderBy = orderBy,
                GetShownPricesAsync = getShownPrices,
                AvailabilityFilter = ProductAvailabilityFilter.Available,
                PublishedOnly = true,
                IncludeSiblingVariants = true,
                NoTracking = true
            }, ct);

            if (backfill?.Items != null)
            {
                foreach (var item in backfill.Items)
                {
                    if (deduplicated.Count >= limit) break;
                    if (seenRoots.Add(item.ProductRootId))
                    {
                        deduplicated.Add(item);
                    }
                }
            }

            return deduplicated;
        }

        var resolvedCollectionId = collectionId;
        if (!resolvedCollectionId.HasValue && !string.IsNullOrWhiteSpace(collectionSlug) && storefrontCatalogService != null)
        {
            var collections = await storefrontCatalogService.GetCollectionsAsync(ct);
            var trimmedSlug = collectionSlug.Trim();
            var match = Guid.TryParse(trimmedSlug, out var parsedId)
                ? collections.FirstOrDefault(c => c.Id == parsedId)
                : collections.FirstOrDefault(c =>
                    string.Equals(c.Slug, trimmedSlug, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Name, trimmedSlug, StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                return [];
            }

            resolvedCollectionId = match.Id;
        }

        var page = await productService.QueryProducts(new ProductQueryParameters
        {
            CurrentPage = 1,
            AmountPerPage = limit * 2,
            CollectionIds = resolvedCollectionId.HasValue ? [resolvedCollectionId.Value] : null,
            OrderBy = orderBy,
            GetShownPricesAsync = getShownPrices,
            AvailabilityFilter = ProductAvailabilityFilter.Available,
            PublishedOnly = true,
            IncludeSiblingVariants = true,
            NoTracking = true
        }, ct);

        return (page?.Items ?? [])
            .DistinctBy(p => p.ProductRootId)
            .Take(limit)
            .ToList();
    }

    private async Task<List<Product>> HydrateBestSellerProductsAsync(List<Product> bestSellers, CancellationToken ct)
    {
        var ids = bestSellers.Select(p => p.Id).Distinct().ToList();
        if (ids.Count == 0)
        {
            return bestSellers;
        }

        var hydrated = await productService.QueryProducts(new ProductQueryParameters
        {
            ProductIds = ids,
            AllVariants = true,
            IncludeSiblingVariants = true,
            PublishedOnly = true,
            CurrentPage = 1,
            AmountPerPage = ids.Count,
            NoTracking = true
        }, ct);

        var hydratedItems = hydrated?.Items?.ToList();
        if (hydratedItems is not { Count: > 0 })
        {
            return bestSellers;
        }

        var byId = hydratedItems.ToDictionary(p => p.Id);
        return bestSellers
            .Select(p => byId.GetValueOrDefault(p.Id, p))
            .ToList();
    }

    private async Task<List<Product>> HydrateMissingSiblingVariantsAsync(List<Product> products, CancellationToken ct)
    {
        var productIdsNeedingHydration = products
            .Where(p => p.Id != Guid.Empty && (p.ProductRoot?.Products?.Count ?? 0) <= 1)
            .Select(p => p.Id)
            .Distinct()
            .ToList();

        if (productIdsNeedingHydration.Count == 0)
        {
            return products;
        }

        var hydrated = await productService.QueryProducts(new ProductQueryParameters
        {
            ProductIds = productIdsNeedingHydration,
            AllVariants = true,
            IncludeSiblingVariants = true,
            CurrentPage = 1,
            AmountPerPage = productIdsNeedingHydration.Count,
            NoTracking = true
        }, ct);

        var hydratedItems = hydrated?.Items?.ToList();
        if (hydratedItems is not { Count: > 0 })
        {
            return products;
        }

        var byId = hydratedItems.ToDictionary(p => p.Id);
        return products
            .Select(p => byId.GetValueOrDefault(p.Id, p))
            .ToList();
    }
}
