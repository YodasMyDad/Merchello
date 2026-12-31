using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Inventory;

public sealed class AdjustStockActionSettings
{
    [Required]
    [Field(
        Label = "Product Variant",
        Description = "Choose the Merchello product variant whose stock should be updated.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ProductPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ProductPickerSingle,
        SupportsBindings = true,
        SortOrder = 1)]
    public string ProductId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Warehouse",
        Description = "The warehouse where stock is held (supports ${...} bindings).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerRequired,
        SupportsBindings = true,
        SortOrder = 2)]
    public string WarehouseId { get; set; } = string.Empty;

    [Field(
        Label = "Mode",
        Description = "Choose whether to adjust stock by a relative delta (+/-) or set an exact stock quantity.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Adjust by Delta (+/-)", "value": "AdjustDelta" }, { "name": "Set Absolute Quantity", "value": "SetAbsolute" }] }]""",
        SortOrder = 3)]
    public string Mode { get; set; } = "AdjustDelta";

    [Required]
    [Field(
        Label = "Quantity / Delta",
        Description = "Relative adjustment (for example 10 or -5) in AdjustDelta mode, or non-negative quantity in SetAbsolute mode. A whole number or a ${...} binding.",
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 4)]
    [JsonConverter(typeof(NumberTextJsonConverter))]
    public string Quantity { get; set; } = "0";

    [Field(
        Label = "Reason",
        Description = "Optional reason recorded in Merchello's immutable InventoryMovement audit ledger (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 5)]
    public string? Reason { get; set; }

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

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this stock change to prevent loops.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
