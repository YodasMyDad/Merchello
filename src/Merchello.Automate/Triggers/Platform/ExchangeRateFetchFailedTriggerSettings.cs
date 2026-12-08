using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Platform;

public sealed class ExchangeRateFetchFailedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Provider Alias",
        Description = "Optional exchange-rate provider alias filter (for example, frankfurter).",
        SortOrder = 1)]
    public string? ProviderAlias { get; set; }

    [Field(
        Label = "Minimum Consecutive Failures",
        Description = "Optional alert threshold (for example, 3 fires only after 3 consecutive fetch failures).",
        SortOrder = 2)]
    public int? MinConsecutiveFailures { get; set; }
}
