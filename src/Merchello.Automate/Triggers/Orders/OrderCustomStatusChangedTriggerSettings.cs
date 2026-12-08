using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class OrderCustomStatusChangedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "From Custom Status Alias",
        Description = "Optional previous custom sub-status alias filter (for example awaiting-engraving). Leave blank to match any.",
        SortOrder = 1)]
    public string? FromCustomStatusAlias { get; set; }

    [Field(
        Label = "To Custom Status Alias",
        Description = "Optional new custom sub-status alias filter (for example ready-for-dispatch). Leave blank to match any.",
        SortOrder = 2)]
    public string? ToCustomStatusAlias { get; set; }

    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse filter. Leave as 'Any warehouse' to match all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SortOrder = 3)]
    public string? WarehouseId { get; set; }
}
