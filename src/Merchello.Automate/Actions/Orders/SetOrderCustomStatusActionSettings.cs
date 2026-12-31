using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class SetOrderCustomStatusActionSettings
{
    [Required]
    [Field(
        Label = "Order",
        Description = "Choose the Merchello fulfillment order to update.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string OrderId { get; set; } = string.Empty;

    [Field(
        Label = "Custom Order Status",
        Description = "Choose the custom order sub-status to assign, or leave as 'Clear custom status' to clear it.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderCustomStatusPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.OrderCustomStatusClearable,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    public string? CustomStatusAliasOrId { get; set; }

    [Field(
        Label = "Sync Core Order Status",
        Description = "When checked, also transitions the order's core lifecycle status to match the custom status's mapped status. An order on hold keeps its hold unless the custom status stands for Cancelled.",
        SortOrder = 3)]
    public bool SyncMappedOrderStatus { get; set; }

    [Field(
        Label = "Reason",
        Description = "Optional reason recorded on the invoice timeline, for your staff only. It is not sent to webhooks. Supports ${...} bindings.",
        SupportsBindings = true,
        SortOrder = 4)]
    public string? Reason { get; set; }

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this change to prevent accidental loops.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
