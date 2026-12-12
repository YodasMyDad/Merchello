using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Customers;

public sealed class ManageCustomerSegmentActionSettings
{
    [Required]
    [Field(
        Label = "Customer",
        Description = "Choose the Merchello customer to add or remove.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string CustomerId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Manual Customer Segment",
        Description = "Choose the manual Merchello customer segment to modify (automated segments cannot be manually modified).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerSegmentPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ManualSegmentPicker,
        SupportsBindings = true,
        SortOrder = 2)]
    public string SegmentId { get; set; } = string.Empty;

    [Field(
        Label = "Mode",
        Description = "Whether to add the customer to or remove them from the manual segment.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Add Member", "value": "Add" }, { "name": "Remove Member", "value": "Remove" }] }]""",
        SortOrder = 3)]
    public string Mode { get; set; } = "Add";

    [Field(
        Label = "Notes",
        Description = "Optional notes recorded when adding the customer to the segment (supports ${...} bindings).",
        SupportsBindings = true,
        VisibleWhen = nameof(Mode),
        VisibleWhenValues = ["Add"],
        SortOrder = 4)]
    public string? Notes { get; set; }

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
}
