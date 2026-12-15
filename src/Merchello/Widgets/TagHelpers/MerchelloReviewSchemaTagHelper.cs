using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Server-side Razor TagHelper for <c>&lt;merchello-review-schema product-root-id="..." /&gt;</c>
/// emitting valid Schema.org <c>AggregateRating</c> + top <c>Review</c> JSON-LD with zero JS dependency.
/// </summary>
[HtmlTargetElement("merchello-review-schema", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloReviewSchemaTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("product-root-id")]
    public Guid ProductRootId { get; set; }

    [HtmlAttributeName("product-name")]
    public string? ProductName { get; set; }

    [HtmlAttributeName("product-url")]
    public string? ProductUrl { get; set; }

    [HtmlAttributeName("sku")]
    public string? Sku { get; set; }

    [HtmlAttributeName("max-reviews")]
    public int MaxReviews { get; set; } = 5;

    [HtmlAttributeName("view-name")]
    public string? ViewName { get; set; }

    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = default!;

    public override async Task ProcessAsync(TagHelperContext context, TagHelperOutput output)
    {
        if (ProductRootId == Guid.Empty)
        {
            output.SuppressOutput();
            return;
        }

        ((IViewContextAware)viewComponentHelper).Contextualize(ViewContext);
        var content = await viewComponentHelper.InvokeAsync("MerchelloReviewSchema", new
        {
            productRootId = ProductRootId,
            productName = ProductName,
            productUrl = ProductUrl,
            sku = Sku,
            maxReviews = MaxReviews,
            viewName = ViewName
        });

        output.TagName = null;
        output.Content.SetHtmlContent(content);
    }
}
