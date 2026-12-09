using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class OrderStatusChangedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "From Status",
        Description = "Optional previous status filter. Leave blank to match any previous status.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.OrderStatusesOptional,
        SortOrder = 1)]
    public string? FromStatus { get; set; }

    [Field(
        Label = "To Status",
        Description = "Optional new status filter. Leave blank to match any new status.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.OrderStatusesOptional,
        SortOrder = 2)]
    public string? ToStatus { get; set; }

    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse filter. Leave as 'Any warehouse' to match all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SortOrder = 3)]
    public string? WarehouseId { get; set; }
}
