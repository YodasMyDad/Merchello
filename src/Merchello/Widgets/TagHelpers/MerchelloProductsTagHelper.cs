using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Storefront.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Razor TagHelper for <c>&lt;merchello-products collection-slug="clothing" take="4" /&gt;</c>.
/// Invokes <c>MerchelloProductGrid</c> to render an SEO-friendly server-side product grid.
/// </summary>
[HtmlTargetElement("merchello-products", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloProductsTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("products")]
    public IEnumerable<Product>? Products { get; set; }

    [HtmlAttributeName("collection-id")]
    public Guid? CollectionId { get; set; }

    [HtmlAttributeName("collection-slug")]
    public string? CollectionSlug { get; set; }

    [HtmlAttributeName("best-sellers")]
    public bool BestSellers { get; set; }

    [HtmlAttributeName("take")]
    public int Take { get; set; } = 8;

    [HtmlAttributeName("columns")]
    public int Columns { get; set; } = 4;

    [HtmlAttributeName("order-by")]
    public ProductOrderBy OrderBy { get; set; } = ProductOrderBy.DateCreated;

    [HtmlAttributeName("display-context")]
    public StorefrontDisplayContext? DisplayContext { get; set; }

    [HtmlAttributeName("preloaded-images")]
    public Dictionary<Guid, string>? PreloadedImages { get; set; }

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

    [HtmlAttributeName("empty-message")]
    public string? EmptyMessage { get; set; }

    [HtmlAttributeName("card-view-name")]
    public string? CardViewName { get; set; }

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

        var content = await viewComponentHelper.InvokeAsync("MerchelloProductGrid", new
        {
            products = Products,
            collectionId = CollectionId,
            collectionSlug = CollectionSlug,
            bestSellers = BestSellers,
            take = Take,
            columns = Columns,
            orderBy = OrderBy,
            displayContext = DisplayContext,
            preloadedImages = PreloadedImages,
            headingTag = HeadingTag,
            preferVariantUrl = PreferVariantUrl,
            showAddToCart = ShowAddToCart,
            openCartOnAdd = OpenCartOnAdd,
            showTaxNote = ShowTaxNote,
            emptyMessage = EmptyMessage,
            cardViewName = CardViewName,
            cssClass = CssClass,
            viewName = ViewName
        });

        output.TagName = null;
        output.Content.SetHtmlContent(content);
    }
}
