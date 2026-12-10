using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Extensibility;

public sealed class InvokeMerchelloActionActionSettings
{
    [Required]
    [Field(
        Label = "Merchello Action",
        Description = "Select a discovered ServerSide IMerchelloAction plugin (supports ${...} bindings).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ServerSideActionPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string ActionKey { get; set; } = string.Empty;

    [Field(
        Label = "Invoice ID",
        Description = "Optional invoice GUID passed in the action context (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 2)]
    public string? InvoiceId { get; set; }

    [Field(
        Label = "Order ID",
        Description = "Optional order GUID passed in the action context (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 3)]
    public string? OrderId { get; set; }

    [Field(
        Label = "Product Root ID",
        Description = "Optional product root GUID passed in the action context (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 4)]
    public string? ProductRootId { get; set; }

    [Field(
        Label = "Product Variant ID",
        Description = "Optional product variant GUID passed in the action context (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 5)]
    public string? ProductId { get; set; }

    [Field(
        Label = "Customer ID",
        Description = "Optional customer GUID passed in the action context (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 6)]
    public string? CustomerId { get; set; }

    [Field(
        Label = "Warehouse ID",
        Description = "Optional warehouse GUID passed in the action context (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 7)]
    public string? WarehouseId { get; set; }

    [Field(
        Label = "Supplier ID",
        Description = "Optional supplier GUID passed in the action context (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 8)]
    public string? SupplierId { get; set; }

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope. Leave blank to infer from the target invoice/order or use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        SupportsBindings = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }
}
