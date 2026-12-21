using Merchello.Core.Reviews.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders the full Product Reviews section (&lt;merchello-product-reviews&gt;) with histogram, photo gallery,
/// filters, sorting, verified buyer badges, merchant replies, helpfulness voting, and review submission form.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ProductReviews.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloProductReviews")]
public class MerchelloProductReviewsViewComponent(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public IViewComponentResult Invoke(
        Guid productRootId,
        Guid? productId = null,
        string apiBase = "/api/merchello/storefront/reviews",
        int pageSize = 10,
        string? storeKey = null,
        string? culture = null,
        bool includeScript = false,
        string? cssClass = null,
        string? viewName = null,
        string? sort = null)
    {
        var model = new MerchelloProductReviewsViewModel
        {
            ProductRootId = productRootId,
            ProductId = productId,
            ApiBase = apiBase,
            PageSize = Math.Clamp(pageSize, 1, 50),
            Sort = NormalizeSort(sort),
            StoreKey = ResolveStoreKey(storeKey),
            Culture = culture,
            IncludeScript = includeScript,
            CssClass = cssClass
        };

        return View(ResolveWidgetViewPath("ProductReviews", viewName), model);
    }

    private static string? NormalizeSort(string? sort)
    {
        if (string.IsNullOrWhiteSpace(sort))
        {
            return null;
        }

        var trimmed = sort.Trim();
        return Enum.GetNames<ReviewSortOrder>()
            .FirstOrDefault(name => string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
