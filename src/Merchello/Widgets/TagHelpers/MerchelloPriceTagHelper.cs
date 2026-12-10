using Merchello.Core.Products.Models;
using Merchello.Core.Storefront.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Razor TagHelper for <c>&lt;merchello-price product="product" /&gt;</c>.
/// Invokes <c>MerchelloPrice</c> to render tax-aware, multi-currency product pricing.
/// </summary>
[HtmlTargetElement("merchello-price", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloPriceTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("product")]
    public Product? Product { get; set; }

    [HtmlAttributeName("display-context")]
    public StorefrontDisplayContext? DisplayContext { get; set; }

    [HtmlAttributeName("show-compare-at")]
    public bool ShowCompareAt { get; set; } = true;

    [HtmlAttributeName("show-tax-note")]
    public bool ShowTaxNote { get; set; } = true;

    [HtmlAttributeName("class")]
    public string? CssClass { get; set; }

    [HtmlAttributeName("view-name")]
    public string? ViewName { get; set; }

    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = default!;

    public override async Task ProcessAsync(TagHelperContext context, TagHelperOutput output)
    {
        if (Product == null)
        {
            output.SuppressOutput();
            return;
        }

        ((IViewContextAware)viewComponentHelper).Contextualize(ViewContext);

        var content = await viewComponentHelper.InvokeAsync("MerchelloPrice", new
        {
            product = Product,
            displayContext = DisplayContext,
            showCompareAt = ShowCompareAt,
            showTaxNote = ShowTaxNote,
            cssClass = CssClass,
            viewName = ViewName
        });

        output.TagName = null;
        output.Content.SetHtmlContent(content);
    }
}
