using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Inventory;

public sealed class StockAdjustedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse filter. Leave as 'Any warehouse' to trigger for all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SortOrder = 1)]
    public string? WarehouseId { get; set; }

    [Field(
        Label = "Change Direction",
        Description = "Optional filter for stock increase, decrease, or reaching out of stock (0 or less).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StockDirectionFilter,
        SortOrder = 2)]
    public string? Direction { get; set; }

    [Field(
        Label = "Minimum Absolute Change",
        Description = "Optional minimum absolute quantity change required to fire (for example, 10).",
        SortOrder = 3)]
    public int? MinAbsoluteChange { get; set; }
}
