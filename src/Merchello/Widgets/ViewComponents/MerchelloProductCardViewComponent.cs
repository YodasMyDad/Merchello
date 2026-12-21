using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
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
/// Renders an SEO-friendly, server-side product card with media resolution, tax-aware pricing,
/// badges, and optional quick add-to-cart action.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ProductCard.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloProductCard")]
public class MerchelloProductCardViewComponent(
    IProductService productService,
    IStorefrontContextService storefrontContext,
    ITaxService taxService,
    ICurrencyService currencyService,
    IPublishedMediaCache? mediaCache = null,
    IMediaService? mediaService = null,
    MediaUrlGeneratorCollection? mediaUrlGenerators = null,
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null,
    IPriceResolutionService? priceResolutionService = null,
    ICheckoutMemberService? checkoutMemberService = null,
    ICustomerSegmentService? customerSegmentService = null,
    ICustomerService? customerService = null,
    ISellingPlanService? sellingPlanService = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public async Task<IViewComponentResult> InvokeAsync(
        Product product,
        StorefrontDisplayContext? displayContext = null,
        string? preloadedImageGuid = null,
        bool hasPreloadedImage = false,
        string? fallbackImageUrl = null,
        string headingTag = "h3",
        bool preferVariantUrl = false,
        bool showAddToCart = false,
        bool openCartOnAdd = true,
        bool showTaxNote = true,
        string? cssClass = null,
        string? viewName = null)
    {
        ArgumentNullException.ThrowIfNull(product);

        var ct = RequestAborted;
        var resolvedDisplayContext = displayContext ?? await storefrontContext.GetDisplayContextAsync(ct);

        var rawImage = preloadedImageGuid;
        if (!hasPreloadedImage)
        {
            var imageDict = await productService.GetProductImagesAsync([product.Id], ct);
            rawImage = imageDict.GetValueOrDefault(product.Id);
        }

        var imageUrl = StorefrontMediaUrlResolver.Resolve(
            rawImage,
            mediaCache,
            mediaService,
            mediaUrlGenerators,
            width: 600,
            height: 600);

        if (string.IsNullOrEmpty(imageUrl) && !string.IsNullOrWhiteSpace(fallbackImageUrl))
        {
            imageUrl = StorefrontMediaUrlResolver.Resolve(
                fallbackImageUrl,
                mediaCache,
                mediaService,
                mediaUrlGenerators,
                width: 600,
                height: 600);
        }

        var memberContext = priceResolutionService != null
            ? await StorefrontWidgetPriceResolver.ResolveMemberContextAsync(
                checkoutMemberService,
                customerSegmentService,
                customerService,
                ct)
            : null;

        var displayPrice = await StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync(
            product,
            resolvedDisplayContext,
            taxService,
            currencyService,
            priceResolutionService,
            memberContext,
            ct: ct);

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

        var variantCount = product.ProductRoot?.Products?.Count ?? 0;
        var productTypeName = product.ProductRoot?.ProductType?.Name;
        ProductRoot? loadedRoot = null;
        if (showAddToCart && variantCount <= 1 && product.ProductRootId != Guid.Empty)
        {
            loadedRoot = await productService.GetProductRoot(
                product.ProductRootId,
                includeProducts: true,
                cancellationToken: ct);
            if (loadedRoot != null)
            {
                if (loadedRoot.Products != null)
                {
                    variantCount = Math.Max(variantCount, loadedRoot.Products.Count);
                }

                if (string.IsNullOrEmpty(productTypeName))
                {
                    productTypeName = loadedRoot.ProductType?.Name;
                }
            }
        }

        var pathPrefix = ResolvePathPrefix();
        var productUrl = BuildProductUrl(
            pathPrefix,
            product.ProductRoot?.RootUrl,
            preferVariantUrl && !product.Default && !string.IsNullOrEmpty(product.Url) ? product.Url : null,
            product.Id);

        var normalizedHeadingTag = headingTag is "h2" or "h3" or "h4" ? headingTag : "h3";
        var isOnSale = product.GetEffectiveSalePricing().IsOnSale ||
            (displayPrice.CompareAtAmount is decimal cmp && cmp > displayPrice.Amount);

        var requiresSellingPlan = false;
        if (sellingPlanService != null && product.ProductRootId != Guid.Empty)
        {
            var spInfo = await sellingPlanService.GetForProductRootAsync(product.ProductRootId, activeOnly: true, ct);
            requiresSellingPlan = spInfo.RequiresSellingPlan;
        }

        var model = new MerchelloProductCardViewModel
        {
            ProductId = product.Id,
            ProductRootId = product.ProductRootId,
            Name = product.ProductRoot?.RootName ?? product.Name ?? "Product",
            Sku = product.Sku,
            ProductTypeName = productTypeName,
            IsDigitalProduct = product.ProductRoot?.IsDigitalProduct ?? false,
            IsSubscriptionProduct = (product.ProductRoot?.IsSubscriptionProduct ?? false) || requiresSellingPlan,
            RequiresSellingPlan = requiresSellingPlan,
            IsBundle = product.IsBundle,
            OnSale = isOnSale,
            CanPurchase = product.AvailableForPurchase && product.CanPurchase,
            HasMultipleVariants = variantCount > 1,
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
            StoreKey = ResolveStoreKey(),
            CssClass = cssClass
        };

        ViewData["HasRequiredOptions"] = HasRequiredOptions(product, loadedRoot);

        return View(ResolveWidgetViewPath("ProductCard", viewName), model);
    }

    public static bool HasRequiredOptions(Product product, ProductRoot? loadedRoot = null)
    {
        ArgumentNullException.ThrowIfNull(product);

        var options = loadedRoot?.ProductOptions is { Count: > 0 }
            ? loadedRoot.ProductOptions
            : product.ProductRoot?.ProductOptions;

        return options is { Count: > 0 } &&
            options.Any(o => !o.IsVariant && (o.IsRequired || o.InputType != OptionInputType.Select));
    }
}
