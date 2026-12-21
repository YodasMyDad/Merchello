using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the Gift Card Balance Lookup widget.
/// Override at <c>~/Views/Shared/Merchello/Widgets/GiftCardBalance.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloGiftCardBalance")]
public class MerchelloGiftCardBalanceViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        string apiBase = "/api/merchello/checkout/gift-cards",
        string heading = "Check Gift Card Balance",
        bool showPin = true,
        bool requirePin = false,
        string? storeKey = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? culture = null)
    {
        var model = new MerchelloGiftCardBalanceViewModel
        {
            ApiBase = apiBase,
            Heading = heading,
            ShowPin = showPin,
            RequirePin = requirePin,
            StoreKey = ResolveStoreKey(storeKey),
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        ViewData["Culture"] = ResolveCulture(culture);

        return View(ResolveWidgetViewPath("GiftCardBalance", viewName), model);
    }
}
