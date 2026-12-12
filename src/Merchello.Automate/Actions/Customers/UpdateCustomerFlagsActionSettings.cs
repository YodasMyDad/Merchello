using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Customers;

public sealed class UpdateCustomerFlagsActionSettings
{
    [Required]
    [Field(
        Label = "Customer",
        Description = "Choose the Merchello customer to update.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string CustomerId { get; set; } = string.Empty;

    [Field(
        Label = "Flagged (Risk / Review)",
        Description = "Optional update for Customer.IsFlagged.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateBoolean,
        SortOrder = 2)]
    public string? IsFlagged { get; set; }

    [Field(
        Label = "Accepts Marketing",
        Description = "Optional update for Customer.AcceptsMarketing.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateBoolean,
        SortOrder = 3)]
    public string? AcceptsMarketing { get; set; }

    [Field(
        Label = "Tax Exempt",
        Description = "Optional update for Customer.TaxExempt.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateBoolean,
        SortOrder = 4)]
    public string? TaxExempt { get; set; }

    [Field(
        Label = "Append Note",
        Description = "Optional note text appended to Customer.Notes (supports ${...} bindings).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.TextArea,
        SupportsBindings = true,
        SortOrder = 5)]
    public string? AppendNote { get; set; }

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
        Description = "When checked, suppresses Merchello Automate trigger bridging for this customer update.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
