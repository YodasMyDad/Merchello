using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Inventory;

public sealed class LowStockTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse filter. Leave as 'Any warehouse' to monitor all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SortOrder = 1)]
    public string? WarehouseId { get; set; }

    [Field(
        Label = "Maximum Stock Level",
        Description = "Optional upper stock bound (for example 0 to trigger only on complete stockouts).",
        SortOrder = 2)]
    public int? MaxStock { get; set; }
}
