using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Razor TagHelper for <c>&lt;merchello-star-rating product-root-id="..." /&gt;</c>.
/// </summary>
[HtmlTargetElement("merchello-star-rating", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloStarRatingTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("product-root-id")]
    public Guid ProductRootId { get; set; }

    [HtmlAttributeName("api-base")]
    public string ApiBase { get; set; } = "/api/merchello/storefront/reviews";

    [HtmlAttributeName("hide-if-empty")]
    public bool HideIfEmpty { get; set; }

    [HtmlAttributeName("compact")]
    public bool Compact { get; set; }

    [HtmlAttributeName("scroll-to")]
    public string? ScrollTo { get; set; }

    [HtmlAttributeName("store-key")]
    public string? StoreKey { get; set; }

    [HtmlAttributeName("culture")]
    public string? Culture { get; set; }

    [HtmlAttributeName("include-script")]
    public bool IncludeScript { get; set; }

    [HtmlAttributeName("class")]
    public string? CssClass { get; set; }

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
        var content = await viewComponentHelper.InvokeAsync("MerchelloStarRating", new
        {
            productRootId = ProductRootId,
            apiBase = ApiBase,
            hideIfEmpty = HideIfEmpty,
            compact = Compact,
            scrollTo = ScrollTo,
            storeKey = StoreKey,
            culture = Culture,
            includeScript = IncludeScript,
            cssClass = CssClass,
            viewName = ViewName
        });

        output.TagName = null;
        output.Content.SetHtmlContent(content);
    }
}
