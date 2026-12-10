using System.Globalization;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders Merchello storefront head metadata (<c>meta[name="merchello-store"]</c>,
/// <c>window.merchelloCurrency</c>, <c>window.merchelloStore</c>) and optional widget CSS/JS assets.
/// Override at <c>~/Views/Shared/Merchello/Widgets/StorefrontHead.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloStorefrontHead")]
public class MerchelloStorefrontHeadViewComponent(
    IStorefrontContextService storefrontContext,
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    private const string DefaultBundleScript = "/App_Plugins/Merchello/js/storefront/widgets.js";

    public async Task<IViewComponentResult> InvokeAsync(
        string? homeUrl = null,
        string? basketUrl = null,
        string? checkoutUrl = null,
        string? pathPrefix = null,
        bool includeScripts = true,
        bool includeStyles = true,
        IEnumerable<string>? scripts = null,
        string? viewName = null)
    {
        var currency = await storefrontContext.GetCurrencyContextAsync(RequestAborted);
        var resolvedPrefix = ResolvePathPrefix(pathPrefix);
        var resolvedStoreKey = ResolveStoreKey();

        var resolvedHomeUrl = !string.IsNullOrWhiteSpace(homeUrl)
            ? homeUrl.Trim()
            : (string.IsNullOrEmpty(resolvedPrefix) ? "/" : resolvedPrefix);

        var resolvedBasketUrl = !string.IsNullOrWhiteSpace(basketUrl)
            ? basketUrl.Trim()
            : (string.IsNullOrEmpty(resolvedPrefix) ? "/basket" : $"{resolvedPrefix}/basket");

        var resolvedCheckoutUrl = ResolveCheckoutUrl(checkoutUrl, resolvedPrefix);

        var scriptList = scripts?.Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(NormalizeWidgetScriptUrl)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (includeScripts && (scriptList == null || scriptList.Count == 0))
        {
            scriptList = [DefaultBundleScript];
        }

        var cultureName = string.IsNullOrWhiteSpace(CultureInfo.CurrentUICulture.Name)
            ? "en"
            : CultureInfo.CurrentUICulture.Name;
        var isRtl = checkoutLocalizationService?.IsRightToLeft(cultureName)
            ?? CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;

        var model = new MerchelloStorefrontHeadViewModel
        {
            Currency = currency,
            StoreId = ResolveStoreId()?.ToString(),
            StoreKey = resolvedStoreKey,
            PathPrefix = resolvedPrefix,
            HomeUrl = resolvedHomeUrl,
            BasketUrl = resolvedBasketUrl,
            CheckoutUrl = resolvedCheckoutUrl,
            IncludeScripts = includeScripts,
            IncludeStyles = includeStyles,
            ScriptUrls = includeScripts ? (scriptList ?? []) : [],
            Culture = cultureName,
            Direction = isRtl ? "rtl" : "ltr",
        };

        return View(ResolveWidgetViewPath("StorefrontHead", viewName), model);
    }

    private static string NormalizeWidgetScriptUrl(string script)
    {
        var trimmed = script.Trim();
        if (trimmed.StartsWith('/') || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var file = trimmed.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? trimmed : $"{trimmed}.js";
        return $"/App_Plugins/Merchello/js/storefront/{file}";
    }
}
