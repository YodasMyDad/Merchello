using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Customers;

public sealed class CustomerErasedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Linked Member Deleted Filter",
        Description = "Optional filter for whether the linked Umbraco Member account was also deleted during erasure.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateFilter,
        SortOrder = 1)]
    public string? LinkedMemberDeleted { get; set; }
}
