using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the live Product Stock &amp; Shipping Availability indicator widget.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ProductAvailability.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloProductAvailability")]
public class MerchelloProductAvailabilityViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public async Task<IViewComponentResult> InvokeAsync(
        Guid? productId = null,
        Product? product = null,
        int quantity = 1,
        bool showStockCount = true,
        string apiBase = "/api/merchello/storefront",
        string? storeKey = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? culture = null,
        int? lowStockThreshold = null)
    {
        var resolvedThreshold = lowStockThreshold is > 0 ? lowStockThreshold : null;
        if (!resolvedThreshold.HasValue)
        {
            var settingsSvc = storeSettingsService ?? HttpContext?.RequestServices?.GetService<IMerchelloStoreSettingsService>();
            if (settingsSvc != null)
            {
                var runtime = await settingsSvc.GetRuntimeSettingsAsync(RequestAborted);
                resolvedThreshold = runtime.Merchello.LowStockThreshold;
            }
        }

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

        ViewData["Culture"] = ResolveCulture(culture);
        ViewData["LowStockThreshold"] = resolvedThreshold ?? 5;

        return View(ResolveWidgetViewPath("ProductAvailability", viewName), model);
    }
}
