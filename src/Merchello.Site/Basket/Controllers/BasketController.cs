using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Site.Shared.Controllers;
using Merchello.Site.Shared.Helpers;
using Merchello.Site.Shared.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Logging;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Infrastructure.Persistence;
using Umbraco.Extensions;

namespace Merchello.Site.Basket.Controllers;

public class BasketController(
    IOptions<MerchelloSettings> options,
    ICheckoutService checkoutService,
    IStorefrontContextService storefrontContext,
    IStorefrontDtoMapper storefrontDtoMapper,
    IProductService productService,
    IPublishedMediaCache mediaCache,
    IMediaUrlResolver mediaUrlResolver,
    IUmbracoContextAccessor umbracoContextAccessor,
    IUmbracoDatabaseFactory databaseFactory,
    ServiceContext services,
    AppCaches appCaches,
    IProfilingLogger profilingLogger,
    IPublishedUrlProvider publishedUrlProvider,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IPendingDiscountCodeService? pendingDiscountCodeService = null)
    : BaseController(umbracoContextAccessor, databaseFactory, services, appCaches, profilingLogger,
        publishedUrlProvider)
{
    private readonly MerchelloSettings _settings = options.Value;

    private string? PeekPendingDiscountCode(IEnumerable<string?>? appliedCodes = null)
    {
        var pending = pendingDiscountCodeService?.GetPendingCode();
        if (string.IsNullOrWhiteSpace(pending))
        {
            return null;
        }

        if (appliedCodes != null &&
            appliedCodes.Any(c => !string.IsNullOrWhiteSpace(c) &&
                string.Equals(c, pending, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return pending;
    }

    public async Task<IActionResult> Basket(
        Umbraco.Cms.Web.Common.PublishedModels.Basket model,
        CancellationToken cancellationToken = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        var displayContext = await storefrontContext.GetDisplayContextAsync(cancellationToken);
        var currencySymbol = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.CurrencySymbol
            : _settings.CurrencySymbol;

        Dictionary<string, object> itemMetaBySku = new(StringComparer.OrdinalIgnoreCase);

        if (basket == null || basket.LineItems.Count == 0)
        {
            var emptyDto = storefrontDtoMapper.MapBasket(
                null,
                displayContext,
                currencySymbol);
            emptyDto.PendingDiscountCode = PeekPendingDiscountCode();
            ViewBag.BasketData = emptyDto;
        }
        else
        {
            var availability = await storefrontContext.GetBasketAvailabilityAsync(
                basket.LineItems,
                ct: cancellationToken);
            var basketDto = storefrontDtoMapper.MapBasket(
                basket,
                displayContext,
                currencySymbol,
                availability);
            await storefrontDtoMapper.PopulateRenewalShippingAsync(basketDto, basket, cancellationToken);
            basketDto.PendingDiscountCode = PeekPendingDiscountCode(
                basketDto.AppliedDiscounts?.Select(d => d.Code));
            ViewBag.BasketData = basketDto;

            var productIds = basket.LineItems
                .Where(li => li.ProductId.HasValue)
                .Select(li => li.ProductId!.Value)
                .Distinct()
                .ToList();

            if (productIds.Count > 0)
            {
                var imagesByProductId = await productService.GetProductImagesAsync(productIds, cancellationToken);
                var productsPage = await productService.QueryProducts(new ProductQueryParameters
                {
                    ProductIds = productIds,
                    AllVariants = true,
                    AmountPerPage = productIds.Count,
                    NoTracking = true
                }, cancellationToken);

                foreach (var product in productsPage.Items)
                {
                    if (string.IsNullOrWhiteSpace(product.Sku))
                    {
                        continue;
                    }

                    string? imageUrl = null;
                    if (imagesByProductId.TryGetValue(product.Id, out var imageGuid)
                        && !string.IsNullOrEmpty(imageGuid)
                        && Guid.TryParse(imageGuid, out var guid))
                    {
                        imageUrl = mediaCache.GetById(guid)?.GetCropUrl(width: 160, height: 160)
                            ?? mediaUrlResolver.ResolveMediaUrl(guid);
                    }

                    if (string.IsNullOrEmpty(imageUrl))
                    {
                        var variantColor = product.Name?.Split('-', StringSplitOptions.TrimEntries).FirstOrDefault();
                        imageUrl = StarterProductImageCatalog.GetVariantImagePath(
                            product.ProductRoot?.RootName ?? product.Name,
                            variantColor,
                            product.ProductRoot?.ProductType?.Name);
                    }

                    var pathPrefix = StorefrontSiteHelper.GetStorePathPrefix(HttpContext, model.Root());
                    var productUrl = product.ProductRoot?.RootUrl != null
                        ? StorefrontSiteHelper.BuildProductUrl(
                            pathPrefix,
                            product.ProductRoot.RootUrl,
                            !product.Default && !string.IsNullOrEmpty(product.Url) ? product.Url : null)
                        : null;

                    itemMetaBySku[product.Sku] = new
                    {
                        imageUrl,
                        productUrl
                    };
                }
            }
        }

        ViewBag.BasketItemMeta = itemMetaBySku;

        return CurrentTemplate(model);
    }
}
