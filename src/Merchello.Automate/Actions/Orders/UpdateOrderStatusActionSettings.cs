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
        Description = "Optional reason recorded on the status transition (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 3)]
    public string? Reason { get; set; }

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this status change to prevent accidental loops.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
