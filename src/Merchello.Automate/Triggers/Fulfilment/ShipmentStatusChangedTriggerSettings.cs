using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Fulfilment;

public sealed class ShipmentStatusChangedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "From Status",
        Description = "Optional previous shipment status filter.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ShipmentStatusesOptional,
        SortOrder = 1)]
    public string? FromStatus { get; set; }

    [Field(
        Label = "To Status",
        Description = "Optional new shipment status filter (Preparing, Shipped, Delivered, Cancelled).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ShipmentStatusesOptional,
        SortOrder = 2)]
    public string? ToStatus { get; set; }

    [Field(
        Label = "Carrier",
        Description = "Optional carrier name filter (for example UPS, FedEx, DHL).",
        SortOrder = 3)]
    public string? Carrier { get; set; }
}
