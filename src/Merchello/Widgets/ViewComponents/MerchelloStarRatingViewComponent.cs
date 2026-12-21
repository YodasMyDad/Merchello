using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the compact Star Rating badge widget (&lt;merchello-star-rating&gt;).
/// Override at <c>~/Views/Shared/Merchello/Widgets/StarRating.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloStarRating")]
public class MerchelloStarRatingViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        Guid productRootId,
        string apiBase = "/api/merchello/storefront/reviews",
        bool hideIfEmpty = false,
        bool compact = false,
        string? scrollTo = null,
        string? storeKey = null,
        string? culture = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null)
    {
        var model = new MerchelloStarRatingViewModel
        {
            ProductRootId = productRootId,
            ApiBase = apiBase,
            HideIfEmpty = hideIfEmpty,
            Compact = compact,
            ScrollTo = scrollTo,
            StoreKey = ResolveStoreKey(storeKey),
            Culture = culture,
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        return View(ResolveWidgetViewPath("StarRating", viewName), model);
    }
}
