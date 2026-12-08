using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class SetOrderCustomStatusActionSettings
{
    [Required]
    [Field(
        Label = "Order ID",
        Description = "The Merchello order GUID to update (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string OrderId { get; set; } = string.Empty;

    [Field(
        Label = "Custom Status Alias or ID",
        Description = "Alias (e.g. awaiting-engraving) or GUID of the custom order sub-status. Leave blank to clear.",
        SupportsBindings = true,
        SortOrder = 2)]
    public string? CustomStatusAliasOrId { get; set; }

    [Field(
        Label = "Sync Core Order Status",
        Description = "When checked, also transitions the order's core lifecycle status to match the custom status's mapped status.",
        SortOrder = 3)]
    public bool SyncMappedOrderStatus { get; set; }

    [Field(
        Label = "Reason",
        Description = "Optional reason recorded on the invoice timeline (supports ${...} bindings).",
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
