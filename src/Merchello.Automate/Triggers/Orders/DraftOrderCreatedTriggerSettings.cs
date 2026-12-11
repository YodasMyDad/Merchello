using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class DraftOrderCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Total",
        Description = "Optional minimum draft order total to trigger on.",
        SortOrder = 1)]
    public decimal? MinimumTotal { get; set; }

    [Field(
        Label = "Currency",
        Description = "Optional currency filter. Leave as 'Any currency' to match all currencies.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CurrencyPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CurrencyFilter,
        SortOrder = 2)]
    public string? CurrencyCode { get; set; }
}
