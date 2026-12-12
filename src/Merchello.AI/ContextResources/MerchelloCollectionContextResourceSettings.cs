using System.ComponentModel.DataAnnotations;
using Merchello.AI.Constants;
using Umbraco.AI.Core.EditableModels;

namespace Merchello.AI.ContextResources;

/// <summary>
/// Settings for the <see cref="MerchelloCollectionContextResourceType"/> AI context resource.
/// </summary>
public sealed class MerchelloCollectionContextResourceSettings
{
    [Required]
    [AIField(
        Label = "Product collection",
        Description = "Choose a Merchello product collection to ground AI responses with its products and pricing.",
        EditorUiAlias = MerchelloAIConstants.EditorUiAliases.CollectionPicker,
        EditorConfig = """[{"alias":"maxItems","value":1}]""",
        SortOrder = 1)]
    public string? CollectionId { get; set; }

    [Range(1, 50)]
    [AIField(
        Label = "Max products",
        Description = "Maximum number of products from the collection to include (1 to 50).",
        SortOrder = 2)]
    public int MaxProducts { get; set; } = 20;

    [AIField(
        Label = "Store",
        Description = "Optional Merchello store to scope this collection lookup. Leave empty to use the active or default store.",
        EditorUiAlias = MerchelloAIConstants.EditorUiAliases.StorePicker,
        EditorConfig = """[{"alias":"emptyLabel","value":"Active / default store"}]""",
        SortOrder = 3)]
    public string? StoreId { get; set; }
}
