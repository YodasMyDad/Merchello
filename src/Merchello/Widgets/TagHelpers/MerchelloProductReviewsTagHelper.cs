using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Razor TagHelper for <c>&lt;merchello-product-reviews product-root-id="..." /&gt;</c>.
/// </summary>
[HtmlTargetElement("merchello-product-reviews", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloProductReviewsTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("product-root-id")]
    public Guid ProductRootId { get; set; }

    [HtmlAttributeName("product-id")]
    public Guid? ProductId { get; set; }

    [HtmlAttributeName("api-base")]
    public string ApiBase { get; set; } = "/api/merchello/storefront/reviews";

    [HtmlAttributeName("page-size")]
    public int PageSize { get; set; } = 10;

    [HtmlAttributeName("sort")]
    public string? Sort { get; set; }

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
        var content = await viewComponentHelper.InvokeAsync("MerchelloProductReviews", new
        {
            productRootId = ProductRootId,
            productId = ProductId,
            apiBase = ApiBase,
            pageSize = PageSize,
            sort = Sort,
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
