using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Fulfilment;

public sealed class FulfilmentSubmittedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Fulfilment Provider",
        Description = "Optional fulfilment provider filter. Leave as 'Any fulfilment provider' to match all providers.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.FulfilmentProviderPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.FulfilmentProviderFilter,
        SortOrder = 1)]
    public string? ProviderKey { get; set; }

    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse filter. Leave as 'Any warehouse' to match all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SortOrder = 2)]
    public string? WarehouseId { get; set; }
}
