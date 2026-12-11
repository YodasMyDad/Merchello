using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Inventory;

public sealed class GetProductStockActionSettings
{
    [Required]
    [Field(
        Label = "Product Variant",
        Description = "Choose the Merchello product variant to check stock for.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ProductPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ProductPickerSingle,
        SupportsBindings = true,
        SortOrder = 1)]
    public string ProductId { get; set; } = string.Empty;

    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse to scope the stock check. Leave as 'Any warehouse' to aggregate across all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    public string? WarehouseId { get; set; }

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
