using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Customers;

public sealed class CustomerUpdatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Flagged Filter",
        Description = "Optional filter on Customer.IsFlagged.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateFilter,
        SortOrder = 1)]
    public string? IsFlagged { get; set; }

    [Field(
        Label = "Accepts Marketing Filter",
        Description = "Optional filter on Customer.AcceptsMarketing.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateFilter,
        SortOrder = 2)]
    public string? AcceptsMarketing { get; set; }

    [Field(
        Label = "Required Tag",
        Description = "Optional customer tag that must be present on the customer (case-insensitive).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerTagPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CustomerTagFilter,
        SortOrder = 3)]
    public string? RequiredTag { get; set; }
}
