using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Customers;

public sealed class AddCustomerTagActionSettings
{
    [Required]
    [Field(
        Label = "Customer",
        Description = "Choose the Merchello customer to tag or untag.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string CustomerId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Tag",
        Description = "Choose an existing customer tag or enter a new tag name (case-insensitive deduplication).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerTagPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CustomerTagRequired,
        SupportsBindings = true,
        SortOrder = 2)]
    public string Tag { get; set; } = string.Empty;

    [Field(
        Label = "Mode",
        Description = "Whether to add the tag to or remove it from the customer.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Add Tag", "value": "Add" }, { "name": "Remove Tag", "value": "Remove" }] }]""",
        SortOrder = 3)]
    public string Mode { get; set; } = "Add";

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope for workspace authorization. Leave as 'Default store' to use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StorePickerActionOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this customer tag change.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
