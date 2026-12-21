using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the Customer Account Portal widget pre-wired with store routing and checkout/login URLs.
/// Override at <c>~/Views/Shared/Merchello/Widgets/AccountPortal.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloAccountPortal")]
public class MerchelloAccountPortalViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        string apiBase = "/api/merchello/account",
        string loginUrl = "/login",
        string? checkoutUrl = null,
        string? storeKey = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? returnUrl = null,
        string? logoutRedirectUrl = null,
        int? ordersPageSize = null,
        string? culture = null)
    {
        var prefix = ResolvePathPrefix();
        var model = new MerchelloAccountPortalViewModel
        {
            ApiBase = apiBase,
            LoginUrl = loginUrl,
            ReturnUrl = returnUrl,
            LogoutRedirectUrl = logoutRedirectUrl,
            CheckoutUrl = ResolveCheckoutUrl(checkoutUrl, prefix),
            StoreKey = ResolveStoreKey(storeKey),
            OrdersPageSize = ordersPageSize,
            Culture = culture,
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        return View(ResolveWidgetViewPath("AccountPortal", viewName), model);
    }
}
