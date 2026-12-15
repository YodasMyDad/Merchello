using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Razor TagHelper for <c>&lt;merchello-reviews-carousel count="6" min-rating="4" /&gt;</c>.
/// </summary>
[HtmlTargetElement("merchello-reviews-carousel", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloReviewsCarouselTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("api-base")]
    public string ApiBase { get; set; } = "/api/merchello/storefront/reviews";

    [HtmlAttributeName("count")]
    public int Count { get; set; } = 6;

    [HtmlAttributeName("min-rating")]
    public int MinRating { get; set; } = 4;

    [HtmlAttributeName("heading")]
    public string? Heading { get; set; }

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
        ((IViewContextAware)viewComponentHelper).Contextualize(ViewContext);
        var content = await viewComponentHelper.InvokeAsync("MerchelloReviewsCarousel", new
        {
            apiBase = ApiBase,
            count = Count,
            minRating = MinRating,
            heading = Heading,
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
