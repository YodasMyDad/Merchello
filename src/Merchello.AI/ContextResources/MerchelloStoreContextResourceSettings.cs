using Merchello.AI.Constants;
using Umbraco.AI.Core.EditableModels;

namespace Merchello.AI.ContextResources;

/// <summary>
/// Settings for the <see cref="MerchelloStoreContextResourceType"/> AI context resource.
/// </summary>
public sealed class MerchelloStoreContextResourceSettings
{
    [AIField(
        Label = "Store",
        Description = "Choose the Merchello store to ground AI responses with. Leave empty to use the default store.",
        EditorUiAlias = MerchelloAIConstants.EditorUiAliases.StorePicker,
        EditorConfig = """[{"alias":"emptyLabel","value":"Default store"}]""",
        SortOrder = 1)]
    public string? StoreId { get; set; }

    [AIField(
        Label = "Include warehouses",
        Description = "Include configured warehouse names and codes in the store context.",
        SortOrder = 2)]
    public bool IncludeWarehouses { get; set; } = true;

    [AIField(
        Label = "Include markets",
        Description = "Include active regional markets, currencies, and pricing rules in the store context.",
        SortOrder = 3)]
    public bool IncludeMarkets { get; set; } = true;
}
