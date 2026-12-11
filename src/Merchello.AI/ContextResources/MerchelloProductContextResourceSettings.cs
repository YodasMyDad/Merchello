using System.ComponentModel.DataAnnotations;
using Merchello.AI.Constants;
using Umbraco.AI.Core.EditableModels;

namespace Merchello.AI.ContextResources;

/// <summary>
/// Settings for the <see cref="MerchelloProductContextResourceType"/> AI context resource.
/// </summary>
public sealed class MerchelloProductContextResourceSettings
{
    [Required]
    [AIField(
        Label = "Product",
        Description = "Choose a Merchello product to ground AI responses with live catalog details, variants, options, and SEO metadata.",
        EditorUiAlias = MerchelloAIConstants.EditorUiAliases.ProductRootPicker,
        SortOrder = 1)]
    public string? ProductRootId { get; set; }

    [AIField(
        Label = "Include variants",
        Description = "Include variant SKUs, prices, and availability in the context.",
        SortOrder = 2)]
    public bool IncludeVariants { get; set; } = true;
}
