using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Site.Shared.Helpers;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Merchello.Site.Shared.Components.StorefrontCurrency;

/// <summary>
/// ViewComponent that injects currency and multi-store context into the page layout.
/// Called once from Website.cshtml to provide currency and active store routing info to all pages.
/// </summary>
public class StorefrontCurrencyViewComponent(
    IStorefrontContextService storefrontContext,
    IStoreContext? storeContext = null) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync(IPublishedContent? siteRoot = null)
    {
        var context = await storefrontContext.GetCurrencyContextAsync();
        var pathPrefix = StorefrontSiteHelper.GetStorePathPrefix(HttpContext, siteRoot);
        var model = new StorefrontCurrencyViewModel
        {
            Currency = context,
            StoreId = storeContext is { CurrentStoreId: var id } && id != Guid.Empty ? id.ToString() : null,
            StoreKey = !string.IsNullOrWhiteSpace(storeContext?.CurrentStoreKey) ? storeContext.CurrentStoreKey : null,
            PathPrefix = pathPrefix,
            HomeUrl = StorefrontSiteHelper.ResolveHomeUrl(HttpContext, siteRoot),
            BasketUrl = StorefrontSiteHelper.ResolveBasketUrl(HttpContext, siteRoot, storeContext),
            CheckoutUrl = StorefrontSiteHelper.ResolveCheckoutUrl(HttpContext, siteRoot)
        };
        return View(model);
    }
}
