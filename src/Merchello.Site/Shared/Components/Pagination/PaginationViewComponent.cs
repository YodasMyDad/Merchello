using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Site.Shared.Components.Pagination;

public class PaginationViewComponent : ViewComponent
{
    public IViewComponentResult Invoke(
        int currentPage,
        int totalPages,
        int totalItems,
        Func<int, string>? pageUrlBuilder = null)
    {
        var request = ViewContext.HttpContext.Request;
        var basePath = request.Path.HasValue ? request.Path.Value! : "/";

        var preservedParams = request.Query
            .Where(kvp => !string.Equals(kvp.Key, "page", StringComparison.OrdinalIgnoreCase))
            .SelectMany(kvp => kvp.Value
                .Where(v => !string.IsNullOrEmpty(v))
                .Select(v => new KeyValuePair<string, string>(kvp.Key, v!)))
            .ToList();

        string DefaultBuildUrl(int targetPage)
        {
            var qb = new QueryBuilder(preservedParams);
            if (targetPage > 1)
            {
                qb.Add("page", targetPage.ToString());
            }

            return basePath + qb.ToQueryString().Value;
        }

        var model = new PaginationViewModel
        {
            CurrentPage = currentPage,
            TotalPages = totalPages,
            TotalItems = totalItems,
            BuildPageUrl = pageUrlBuilder ?? DefaultBuildUrl
        };

        return View(model);
    }
}
