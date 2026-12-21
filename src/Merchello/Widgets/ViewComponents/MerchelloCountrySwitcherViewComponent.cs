using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the Shipping Country &amp; Currency switcher widget.
/// Override at <c>~/Views/Shared/Merchello/Widgets/CountrySwitcher.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloCountrySwitcher")]
public class MerchelloCountrySwitcherViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        string apiBase = "/api/merchello/storefront",
        string? storeKey = null,
        bool reloadOnChange = true,
        bool compact = false,
        string appearance = "default",
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? culture = null)
    {
        var normalizedAppearance = appearance is "default" or "subtle" or "dark" ? appearance : "default";
        var model = new MerchelloCountrySwitcherViewModel
        {
            ApiBase = apiBase,
            StoreKey = ResolveStoreKey(storeKey),
            ReloadOnChange = reloadOnChange,
            Compact = compact,
            Appearance = normalizedAppearance,
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        ViewData["Culture"] = ResolveCulture(culture);

        return View(ResolveWidgetViewPath("CountrySwitcher", viewName), model);
    }
}
