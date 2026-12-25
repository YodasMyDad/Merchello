using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class UpdateOrderStatusActionSettings
{
    [Required]
    [Field(
        Label = "Order",
        Description = "Choose the Merchello fulfillment order to update.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string OrderId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "New Status",
        Description = "The target order status (for example OnHold, ReadyToFulfill, Processing, Cancelled).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.OrderStatusesRequired,
        SupportsBindings = true,
        SortOrder = 2)]
    public string NewStatus { get; set; } = string.Empty;

    [Field(
        Label = "Reason",
        Description = "Optional. Customers, suppliers and webhooks can receive this text, so do not write internal remarks here. Only a reason for On Hold stays with your staff. Supports ${...} bindings.",
        SupportsBindings = true,
        SortOrder = 3)]
    public string? Reason { get; set; }

    [Field(
        Label = "Release Holds Despite Warnings",
        Description = "An order on hold can have an open dispute, a payment that is missing or was refunded, or too little stock. Leave this off to keep such an order on hold and fail the step. When checked, the automation ends the hold anyway.",
        Group = "Advanced",
        SortOrder = 9)]
    public bool AcceptHoldWarnings { get; set; }

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this status change to prevent accidental loops.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
