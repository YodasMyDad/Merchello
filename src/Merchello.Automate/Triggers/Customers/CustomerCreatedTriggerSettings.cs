using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Customers;

public sealed class CustomerCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Accepts Marketing",
        Description = "Optional filter for customer marketing consent.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateFilter,
        SortOrder = 1)]
    public string? AcceptsMarketing { get; set; }

    [Field(
        Label = "Has Umbraco Member Account",
        Description = "Optional filter for whether the customer is linked to an Umbraco Member.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateFilter,
        SortOrder = 2)]
    public string? HasMemberAccount { get; set; }
}
