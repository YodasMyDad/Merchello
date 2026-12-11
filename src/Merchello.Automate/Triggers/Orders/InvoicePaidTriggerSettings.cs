using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class InvoicePaidTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Payment Provider",
        Description = "Optional payment provider filter. Leave as 'Any payment provider' to match all providers.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentProviderPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.PaymentProviderFilter,
        SortOrder = 1)]
    public string? PaymentProviderAlias { get; set; }

    [Field(
        Label = "Invoice Source",
        Description = "Optional invoice source filter (web, ucp, api, pos, draft, etc.).",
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
