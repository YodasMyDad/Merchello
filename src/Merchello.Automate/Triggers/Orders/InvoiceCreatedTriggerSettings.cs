using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class InvoiceCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Invoice Source",
        Description = "Optional source filter (web, ucp, api, pos, draft, etc.). Leave blank for all sources.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.InvoiceSourcesOptional,
        SortOrder = 1)]
    public string? SourceType { get; set; }

    [Field(
        Label = "Currency",
        Description = "Optional presentment currency filter. Leave as 'Any currency' to match all currencies.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CurrencyPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CurrencyFilter,
        SortOrder = 2)]
    public string? CurrencyCode { get; set; }

    [Field(
        Label = "Minimum Total (Store Currency)",
        Description = "Only fire when the invoice total in store currency is greater than or equal to this amount.",
        SortOrder = 3)]
    public decimal? MinTotalInStoreCurrency { get; set; }
}
