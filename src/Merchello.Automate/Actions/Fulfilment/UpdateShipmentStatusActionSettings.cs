using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Fulfilment;

public sealed class UpdateShipmentStatusActionSettings
{
    [Required]
    [Field(
        Label = "Shipment",
        Description = "Choose the Merchello shipment to update.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ShipmentPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string ShipmentId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "New Status",
        Description = "Target shipment status (Preparing, Shipped, Delivered, Cancelled).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ShipmentStatusesRequired,
        SupportsBindings = true,
        SortOrder = 2)]
    public string NewStatus { get; set; } = string.Empty;

    [Field(
        Label = "Carrier",
        Description = "Optional carrier name (for example UPS, FedEx, DHL).",
        SupportsBindings = true,
        SortOrder = 3)]
    public string? Carrier { get; set; }

    [Field(
        Label = "Tracking Number",
        Description = "Optional carrier tracking number (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 4)]
    public string? TrackingNumber { get; set; }

    [Field(
        Label = "Tracking URL",
        Description = "Optional carrier tracking URL (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 5)]
    public string? TrackingUrl { get; set; }

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this shipment update.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
