using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the slide-over Mini-Cart widget pre-wired with active multi-store routing.
/// Override at <c>~/Views/Shared/Merchello/Widgets/MiniCart.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloMiniCart")]
public class MerchelloMiniCartViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        string apiBase = "/api/merchello/storefront",
        string? checkoutUrl = null,
        string? basketUrl = null,
        string? storeKey = null,
        bool showTrigger = true,
        string triggerLabel = "Cart",
        bool openOnAdd = false,
        bool showPromoCode = true,
        decimal freeShippingThreshold = 0m,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? culture = null)
    {
        var prefix = ResolvePathPrefix();
        var model = new MerchelloMiniCartViewModel
        {
            ApiBase = apiBase,
            CheckoutUrl = ResolveCheckoutUrl(checkoutUrl, prefix),
            BasketUrl = !string.IsNullOrWhiteSpace(basketUrl) ? basketUrl.Trim() : null,
            StoreKey = ResolveStoreKey(storeKey),
            ShowTrigger = showTrigger,
            TriggerLabel = triggerLabel,
            OpenOnAdd = openOnAdd,
            ShowPromoCode = showPromoCode,
            FreeShippingThreshold = freeShippingThreshold,
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        ViewData["Culture"] = ResolveCulture(culture);

        return View(ResolveWidgetViewPath("MiniCart", viewName), model);
    }
}
