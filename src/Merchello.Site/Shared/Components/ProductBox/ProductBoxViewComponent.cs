using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Site.Shared.Helpers;
using Merchello.Site.Shared.Services;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Extensions;

namespace Merchello.Site.Shared.Components.ProductBox;

public class ProductBoxViewComponent(
    IProductService productService,
    IPublishedMediaCache mediaCache,
    IStorefrontContextService storefrontContext,
    ITaxService taxService,
    ICurrencyService currencyService) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync(
        Product product,
        StorefrontDisplayContext? displayContext = null,
        string? preloadedImageGuid = null,
        bool hasPreloadedImage = false,
        string headingTag = "h3",
        bool preferVariantUrl = false)
    {
        ArgumentNullException.ThrowIfNull(product);

        var resolvedDisplayContext = displayContext ?? await storefrontContext.GetDisplayContextAsync();

        string? imageGuid = preloadedImageGuid;
        if (!hasPreloadedImage)
        {
            var imageDict = await productService.GetProductImagesAsync([product.Id]);
            imageGuid = imageDict.GetValueOrDefault(product.Id);
        }

        string? imageUrl = null;
        if (!string.IsNullOrEmpty(imageGuid) && Guid.TryParse(imageGuid, out var guid))
        {
            var media = mediaCache.GetById(guid);
            if (media != null)
            {
                imageUrl = media.GetCropUrl(width: 600, height: 600);
            }
        }

        if (string.IsNullOrEmpty(imageUrl))
        {
            imageUrl = StarterProductImageCatalog.GetProductImagePath(
                product.ProductRoot?.RootName ?? product.Name,
                product.ProductRoot?.ProductType?.Name);
        }

        var displayPrice = await product.GetDisplayPriceAsync(resolvedDisplayContext, taxService, currencyService);

        int? discountPercentage = null;
        if (displayPrice?.CompareAtAmount is decimal compareAt && compareAt > displayPrice.Amount && compareAt > 0)
        {
            var pct = (int)Math.Round((1m - (displayPrice.Amount / compareAt)) * 100m, MidpointRounding.AwayFromZero);
            if (pct > 0)
            {
                discountPercentage = pct;
            }
        }

        var pathPrefix = StorefrontSiteHelper.GetStorePathPrefix(HttpContext);
        var productUrl = product.ProductRoot?.RootUrl != null
            ? StorefrontSiteHelper.BuildProductUrl(
                pathPrefix,
                product.ProductRoot.RootUrl,
                preferVariantUrl && !product.Default && !string.IsNullOrEmpty(product.Url) ? product.Url : null)
            : (string.IsNullOrEmpty(pathPrefix) ? $"/products/{product.Id}" : $"{pathPrefix}/products/{product.Id}");

        var normalizedHeadingTag = headingTag is "h2" or "h3" or "h4" ? headingTag : "h3";

        var effectiveSale = product.GetEffectiveSalePricing();
        var model = new ProductBoxViewModel
        {
            ProductId = product.Id,
            Name = product.ProductRoot?.RootName ?? product.Name ?? "Unknown Product",
            ProductTypeName = product.ProductRoot?.ProductType?.Name,
            IsDigitalProduct = product.ProductRoot?.IsDigitalProduct ?? false,
            Price = effectiveSale.EffectivePrice,
            PreviousPrice = effectiveSale.IsOnSale ? effectiveSale.CompareAtPrice : null,
            OnSale = effectiveSale.IsOnSale,
            DiscountPercentage = discountPercentage,
            ImageUrl = imageUrl,
            ProductUrl = productUrl,
            HeadingTag = normalizedHeadingTag,
            DisplayPrice = displayPrice
        };

        return View(model);
    }
}
