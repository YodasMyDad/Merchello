using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Catalog;

public sealed class ProductCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Digital Product Filter",
        Description = "Optional filter for digital vs physical products.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.TriStateFilter,
        SortOrder = 1)]
    public string? IsDigitalProduct { get; set; }
}
