using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class OrderCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Warehouse",
        Description = "Optional warehouse filter. Leave as 'Any warehouse' to match all warehouses.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.WarehousePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.WarehousePickerOptional,
        SortOrder = 1)]
    public string? WarehouseId { get; set; }

    [Field(
        Label = "Invoice Source",
        Description = "Only fire for orders from a specific channel/source (web, ucp, api, pos, draft, etc.).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.InvoiceSourcesOptional,
        SortOrder = 2)]
    public string? SourceType { get; set; }

    [Field(
        Label = "Minimum Total (Store Currency)",
        Description = "Only fire when the invoice total in store currency is greater than or equal to this amount.",
        SortOrder = 3)]
    public decimal? MinTotalInStoreCurrency { get; set; }
}
