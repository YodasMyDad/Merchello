using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the dynamic Upsells &amp; Cross-Sells shelf widget for product or basket surfaces.
/// Override at <c>~/Views/Shared/Merchello/Widgets/Upsells.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloUpsells")]
public class MerchelloUpsellsViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        Guid? productId = null,
        string location = "basket",
        bool showAddToCart = true,
        bool openCartOnAdd = true,
        string apiBase = "/api/merchello/storefront",
        string? storeKey = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? storePrefix = null,
        string? culture = null)
    {
        var normalizedLocation = productId.HasValue
            ? "product"
            : (location is "basket" or "product" or "checkout" ? location : "basket");

        var model = new MerchelloUpsellsViewModel
        {
            ApiBase = apiBase,
            ProductId = productId,
            Location = normalizedLocation,
            ShowAddToCart = showAddToCart,
            OpenCartOnAdd = openCartOnAdd,
            StoreKey = ResolveStoreKey(storeKey),
            StorePrefix = ResolvePathPrefix(storePrefix),
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        ViewData["Culture"] = ResolveCulture(culture);

        return View(ResolveWidgetViewPath("Upsells", viewName), model);
    }
}
