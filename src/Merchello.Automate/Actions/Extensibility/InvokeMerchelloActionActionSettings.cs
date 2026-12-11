using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Extensibility;

public sealed class InvokeMerchelloActionActionSettings
{
    [Required]
    [Field(
        Label = "Merchello Action",
        Description = "Choose a discovered ServerSide IMerchelloAction plugin.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ServerSideActionPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string ActionKey { get; set; } = string.Empty;

    [Field(
        Label = "Invoice",
        Description = "Optional invoice passed in the action context.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.InvoicePicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Context Entities",
        SortOrder = 2)]
    public string? InvoiceId { get; set; }

    [Field(
        Label = "Order",
        Description = "Optional fulfillment order passed in the action context.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Context Entities",
        SortOrder = 3)]
    public string? OrderId { get; set; }

    [Field(
        Label = "Product",
        Description = "Optional product (root) passed in the action context.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ProductRootPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Context Entities",
        SortOrder = 4)]
    public string? ProductRootId { get; set; }

    [Field(
        Label = "Product Variant",
        Description = "Optional product variant passed in the action context.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ProductPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ProductPickerSingle,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Context Entities",
        SortOrder = 5)]
    public string? ProductId { get; set; }

    [Field(
        Label = "Customer",
        Description = "Optional customer passed in the action context.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Context Entities",
        SortOrder = 6)]
    public string? CustomerId { get; set; }

    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse passed in the action context.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerActionOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Context Entities",
        SortOrder = 7)]
    public string? WarehouseId { get; set; }

    [Field(
        Label = "Supplier",
        Description = "Optional supplier passed in the action context.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.SupplierPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Context Entities",
        SortOrder = 8)]
    public string? SupplierId { get; set; }

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope. Leave as 'Default store' to infer from the target invoice/order or use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StorePickerActionOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }
}
