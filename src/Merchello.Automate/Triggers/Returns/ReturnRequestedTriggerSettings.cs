using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Returns;

public sealed class ReturnRequestedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Return Type",
        Description = "Optional return resolution type filter. Leave blank to match all return types.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ReturnTypesOptional,
        SortOrder = 1)]
    public string? ReturnType { get; set; }
}
