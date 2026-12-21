using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the instant Product Search widget with debounced autocomplete and live previews.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ProductSearch.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloProductSearch")]
public class MerchelloProductSearchViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        string apiBase = "/api/merchello/storefront/catalog",
        string? storeKey = null,
        string? storePrefix = null,
        string placeholder = "Search products...",
        string? resultsUrl = null,
        int maxResults = 6,
        bool showSuggestions = true,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? culture = null)
    {
        var model = new MerchelloProductSearchViewModel
        {
            ApiBase = apiBase,
            StoreKey = ResolveStoreKey(storeKey),
            StorePrefix = ResolvePathPrefix(storePrefix),
            Placeholder = placeholder,
            ResultsUrl = resultsUrl,
            MaxResults = Math.Clamp(maxResults, 1, 24),
            ShowSuggestions = showSuggestions,
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        ViewData["Culture"] = ResolveCulture(culture);

        return View(ResolveWidgetViewPath("ProductSearch", viewName), model);
    }
}
