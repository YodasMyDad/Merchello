using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the live Product Stock &amp; Shipping Availability indicator widget.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ProductAvailability.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloProductAvailability")]
public class MerchelloProductAvailabilityViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        Guid? productId = null,
        Product? product = null,
        int quantity = 1,
        bool showStockCount = true,
        string apiBase = "/api/merchello/storefront",
        string? storeKey = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null)
    {
        var model = new MerchelloProductAvailabilityViewModel
        {
            ProductId = productId ?? product?.Id ?? Guid.Empty,
            Quantity = Math.Max(1, quantity),
            ShowStockCount = showStockCount,
            ApiBase = apiBase,
            StoreKey = ResolveStoreKey(storeKey),
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        return View(ResolveWidgetViewPath("ProductAvailability", viewName), model);
    }
}
