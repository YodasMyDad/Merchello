using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class OrderCustomStatusChangedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "From Custom Status",
        Description = "Optional previous custom order sub-status filter. Leave as 'Any custom status' to match any.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderCustomStatusPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.OrderCustomStatusFilter,
        SortOrder = 1)]
    public string? FromCustomStatusAlias { get; set; }

    [Field(
        Label = "To Custom Status",
        Description = "Optional new custom order sub-status filter. Leave as 'Any custom status' to match any.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderCustomStatusPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.OrderCustomStatusFilter,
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
