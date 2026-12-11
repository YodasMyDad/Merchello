using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Inventory;

public sealed class GetProductStockActionSettings
{
    [Required]
    [Field(
        Label = "Product Variant ID",
        Description = "The Merchello product (variant) GUID to check stock for (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string ProductId { get; set; } = string.Empty;

    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse to scope the stock check. Leave as 'Any warehouse' to aggregate across all warehouses (supports ${...} bindings).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SupportsBindings = true,
        SortOrder = 2)]
    public string? WarehouseId { get; set; }

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope. Leave blank to use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        SupportsBindings = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }
}
