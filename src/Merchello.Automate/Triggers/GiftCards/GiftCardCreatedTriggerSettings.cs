using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.GiftCards;

public sealed class GiftCardCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Initial Balance",
        Description = "Optional minimum initial balance threshold to trigger on.",
        SortOrder = 1)]
    public decimal? MinimumInitialBalance { get; set; }

    [Field(
        Label = "Currency",
        Description = "Optional currency filter. Leave as 'Any currency' to match all currencies.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CurrencyPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CurrencyFilter,
        SortOrder = 2)]
    public string? CurrencyCode { get; set; }
}
