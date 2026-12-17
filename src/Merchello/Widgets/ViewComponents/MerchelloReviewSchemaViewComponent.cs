using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Server-side JSON-LD ViewComponent emitting Schema.org <c>AggregateRating</c> + top <c>Review</c> entries
/// for Google Rich Snippets with zero JS dependency.
/// Override at <c>~/Views/Shared/Merchello/Widgets/ReviewSchema.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloReviewSchema")]
public class MerchelloReviewSchemaViewComponent(
    IReviewService reviewService,
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public async Task<IViewComponentResult> InvokeAsync(
        Guid productRootId,
        string? productName = null,
        string? productUrl = null,
        string? sku = null,
        int maxReviews = 5,
        string? viewName = null,
        bool includeAggregateRating = true)
    {
        if (productRootId == Guid.Empty)
        {
            return View(ResolveWidgetViewPath("ReviewSchema", viewName), new MerchelloReviewSchemaViewModel());
        }

        var summary = await reviewService.GetProductSummaryAsync(productRootId, RequestAborted);
        if (!summary.Enabled || summary.TotalReviews <= 0)
        {
            return View(ResolveWidgetViewPath("ReviewSchema", viewName), new MerchelloReviewSchemaViewModel());
        }

        var topReviews = await reviewService.GetProductReviewsAsync(new StorefrontReviewQueryParameters
        {
            ProductRootId = productRootId,
            SortBy = ReviewSortOrder.MostRecent,
            Page = 1,
            PageSize = Math.Clamp(maxReviews, 0, 10)
        }, RequestAborted);

        if (!includeAggregateRating && !topReviews.Items.Any())
        {
            return View(ResolveWidgetViewPath("ReviewSchema", viewName), new MerchelloReviewSchemaViewModel());
        }

        var trimmedProductUrl = string.IsNullOrWhiteSpace(productUrl) ? null : productUrl.Trim();
        var schema = new Dictionary<string, object>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "Product"
        };
        if (trimmedProductUrl != null)
        {
            schema["@id"] = $"{trimmedProductUrl}#product";
            schema["url"] = trimmedProductUrl;
        }
        if (!string.IsNullOrWhiteSpace(productName))
        {
            schema["name"] = productName.Trim();
        }
        if (!string.IsNullOrWhiteSpace(sku))
        {
            schema["sku"] = sku.Trim();
        }
        if (includeAggregateRating)
        {
            schema["aggregateRating"] = new Dictionary<string, object>
            {
                ["@type"] = "AggregateRating",
                ["ratingValue"] = summary.AverageRating.ToString("0.00", CultureInfo.InvariantCulture),
                ["reviewCount"] = summary.TotalReviews,
                ["bestRating"] = 5,
                ["worstRating"] = 1
            };
        }

        if (topReviews.Items.Any())
        {
            schema["review"] = topReviews.Items.Select(r =>
            {
                var reviewNode = new Dictionary<string, object>
                {
                    ["@type"] = "Review",
                    ["author"] = new Dictionary<string, object>
                    {
                        ["@type"] = "Person",
                        ["name"] = r.AuthorName
                    },
                    ["datePublished"] = r.DateReviewedUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["reviewBody"] = r.Body,
                    ["reviewRating"] = new Dictionary<string, object>
                    {
                        ["@type"] = "Rating",
                        ["ratingValue"] = r.Rating,
                        ["bestRating"] = 5,
                        ["worstRating"] = 1
                    }
                };
                if (!string.IsNullOrWhiteSpace(r.Title))
                {
                    reviewNode["name"] = r.Title;
                }

                return reviewNode;
            }).ToList();
        }

        var safeJson = JsonSerializer.Serialize(schema, JsonOptions).Replace("</", "<\\/", StringComparison.Ordinal);

        return View(
            ResolveWidgetViewPath("ReviewSchema", viewName),
            new MerchelloReviewSchemaViewModel { JsonLd = safeJson });
    }
}
