using System.Globalization;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the drop-in Back-in-Stock Waitlist ("Notify Me") widget for out-of-stock products.
/// Override at <c>~/Views/Shared/Merchello/Widgets/BackInStock.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloBackInStock")]
public class MerchelloBackInStockViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        Guid? productId = null,
        Product? product = null,
        string? email = null,
        string apiBase = "/api/merchello/storefront",
        string? storeKey = null,
        string? culture = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null)
    {
        var model = new MerchelloBackInStockViewModel
        {
            ProductId = productId ?? product?.Id ?? Guid.Empty,
            Email = email,
            ApiBase = apiBase,
            StoreKey = ResolveStoreKey(storeKey),
            Culture = string.IsNullOrWhiteSpace(culture) ? CultureInfo.CurrentUICulture.Name : culture,
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        return View(ResolveWidgetViewPath("BackInStock", viewName), model);
    }
}
