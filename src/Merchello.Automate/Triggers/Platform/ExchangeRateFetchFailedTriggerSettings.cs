using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Platform;

public sealed class ExchangeRateFetchFailedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Exchange Rate Provider",
        Description = "Optional exchange-rate provider filter. Leave as 'Any exchange rate provider' to match all providers.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ExchangeRateProviderPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.ExchangeRateProviderFilter,
        SortOrder = 1)]
    public string? ProviderAlias { get; set; }

    [Field(
        Label = "Minimum Consecutive Failures",
        Description = "Optional alert threshold (for example, 3 fires only after 3 consecutive fetch failures).",
        SortOrder = 2)]
    public int? MinConsecutiveFailures { get; set; }
}
