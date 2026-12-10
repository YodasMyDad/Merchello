using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Merchello.Widgets.TagHelpers;

/// <summary>
/// Razor TagHelper for <c>&lt;merchello-storefront-head /&gt;</c>.
/// Invokes <c>MerchelloStorefrontHead</c> with all parameters optional.
/// </summary>
[HtmlTargetElement("merchello-storefront-head", TagStructure = TagStructure.WithoutEndTag)]
public class MerchelloStorefrontHeadTagHelper(IViewComponentHelper viewComponentHelper) : TagHelper
{
    [HtmlAttributeName("home-url")]
    public string? HomeUrl { get; set; }

    [HtmlAttributeName("basket-url")]
    public string? BasketUrl { get; set; }

    [HtmlAttributeName("checkout-url")]
    public string? CheckoutUrl { get; set; }

    [HtmlAttributeName("path-prefix")]
    public string? PathPrefix { get; set; }

    [HtmlAttributeName("include-scripts")]
    public bool IncludeScripts { get; set; } = true;

    [HtmlAttributeName("include-styles")]
    public bool IncludeStyles { get; set; } = true;

    [HtmlAttributeName("scripts")]
    public string? Scripts { get; set; }

    [HtmlAttributeName("view-name")]
    public string? ViewName { get; set; }

    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = default!;

    public override async Task ProcessAsync(TagHelperContext context, TagHelperOutput output)
    {
        ((IViewContextAware)viewComponentHelper).Contextualize(ViewContext);

        IEnumerable<string>? parsedScripts = !string.IsNullOrWhiteSpace(Scripts)
            ? Scripts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;

        var content = await viewComponentHelper.InvokeAsync("MerchelloStorefrontHead", new
        {
            homeUrl = HomeUrl,
            basketUrl = BasketUrl,
            checkoutUrl = CheckoutUrl,
            pathPrefix = PathPrefix,
            includeScripts = IncludeScripts,
            includeStyles = IncludeStyles,
            scripts = parsedScripts,
            viewName = ViewName
        });

        output.TagName = null;
        output.Content.SetHtmlContent(content);
    }
}
