using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the Storewide Reviews Carousel widget (&lt;merchello-reviews-carousel&gt;) for homepages and landing pages.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ReviewsCarousel.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloReviewsCarousel")]
public class MerchelloReviewsCarouselViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        string apiBase = "/api/merchello/storefront/reviews",
        int count = 6,
        int minRating = 4,
        string? heading = null,
        string? storeKey = null,
        string? culture = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? storePrefix = null)
    {
        var model = new MerchelloReviewsCarouselViewModel
        {
            ApiBase = apiBase,
            Count = Math.Clamp(count, 1, 24),
            MinRating = Math.Clamp(minRating, 1, 5),
            Heading = heading,
            StoreKey = ResolveStoreKey(storeKey),
            Culture = ResolveCulture(culture),
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        ViewData["StorePrefix"] = ResolvePathPrefix(storePrefix);

        return View(ResolveWidgetViewPath("ReviewsCarousel", viewName), model);
    }
}
