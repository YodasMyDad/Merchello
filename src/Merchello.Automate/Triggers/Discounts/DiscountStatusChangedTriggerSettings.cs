using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Discounts;

public sealed class DiscountStatusChangedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "From Status",
        Description = "Optional previous discount status filter.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.DiscountStatusesOptional,
        SortOrder = 1)]
    public string? FromStatus { get; set; }

    [Field(
        Label = "To Status",
        Description = "Optional new discount status filter (for example, Active or Expired).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.DiscountStatusesOptional,
        SortOrder = 2)]
    public string? ToStatus { get; set; }
}
