using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Inventory;

public sealed class GetLowStockProductsActionSettings
{
    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse to scope the low-stock report. Leave as 'Any warehouse' to include all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 1)]
    public string? WarehouseId { get; set; }

    [Field(
        Label = "Maximum Results",
        Description = "Maximum number of low-stock items to return (clamped to Merchello:Automate:MaxSearchResults, default 50, max 100).",
        SortOrder = 2)]
    public int? MaxResults { get; set; } = 50;

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope. Leave as 'Default store' to use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StorePickerActionOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }
}
