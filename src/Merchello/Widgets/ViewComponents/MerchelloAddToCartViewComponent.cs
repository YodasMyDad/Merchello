using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders a drop-in Add to Cart widget pre-wired with active store context and product availability.
/// Override at <c>~/Views/Shared/Merchello/Widgets/AddToCart.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloAddToCart")]
public class MerchelloAddToCartViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        Guid? productId = null,
        Product? product = null,
        int quantity = 1,
        bool showQuantity = false,
        string label = "Add to Cart",
        string addedLabel = "Added!",
        string soldOutLabel = "Out of Stock",
        bool? disabled = null,
        bool openCart = true,
        string apiBase = "/api/merchello/storefront",
        string? storeKey = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? culture = null)
    {
        var resolvedId = productId ?? product?.Id ?? Guid.Empty;
        var isDisabled = disabled ?? (product != null && (!product.AvailableForPurchase || !product.CanPurchase));

        var model = new MerchelloAddToCartViewModel
        {
            ProductId = resolvedId,
            Quantity = Math.Max(1, quantity),
            ShowQuantity = showQuantity,
            Label = label,
            AddedLabel = addedLabel,
            SoldOutLabel = soldOutLabel,
            Disabled = isDisabled,
            OpenCart = openCart,
            ApiBase = apiBase,
            StoreKey = ResolveStoreKey(storeKey),
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        ViewData["Culture"] = ResolveCulture(culture);

        return View(ResolveWidgetViewPath("AddToCart", viewName), model);
    }
}
