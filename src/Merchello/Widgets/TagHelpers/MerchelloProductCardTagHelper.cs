using Merchello.Core.Products.Models;
using Merchello.Core.Storefront.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Razor TagHelper for <c>&lt;merchello-product-card product="product" /&gt;</c>.
/// Invokes <c>MerchelloProductCard</c> with optional quick add-to-cart and view override support.
/// </summary>
[HtmlTargetElement("merchello-product-card", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloProductCardTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("product")]
    public Product? Product { get; set; }

    [HtmlAttributeName("display-context")]
    public StorefrontDisplayContext? DisplayContext { get; set; }

    [HtmlAttributeName("preloaded-image-guid")]
    public string? PreloadedImageGuid { get; set; }

    [HtmlAttributeName("has-preloaded-image")]
    public bool HasPreloadedImage { get; set; }

    [HtmlAttributeName("fallback-image-url")]
    public string? FallbackImageUrl { get; set; }

    [HtmlAttributeName("heading-tag")]
    public string HeadingTag { get; set; } = "h3";

    [HtmlAttributeName("prefer-variant-url")]
    public bool PreferVariantUrl { get; set; }

    [HtmlAttributeName("show-add-to-cart")]
    public bool ShowAddToCart { get; set; }

    [HtmlAttributeName("open-cart-on-add")]
    public bool OpenCartOnAdd { get; set; } = true;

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

        var content = await viewComponentHelper.InvokeAsync("MerchelloProductCard", new
        {
            product = Product,
            displayContext = DisplayContext,
            preloadedImageGuid = PreloadedImageGuid,
            hasPreloadedImage = HasPreloadedImage,
            fallbackImageUrl = FallbackImageUrl,
            headingTag = HeadingTag,
            preferVariantUrl = PreferVariantUrl,
            showAddToCart = ShowAddToCart,
            openCartOnAdd = OpenCartOnAdd,
            showTaxNote = ShowTaxNote,
            cssClass = CssClass,
            viewName = ViewName
        });

        output.TagName = null;
        output.Content.SetHtmlContent(content);
    }
}
