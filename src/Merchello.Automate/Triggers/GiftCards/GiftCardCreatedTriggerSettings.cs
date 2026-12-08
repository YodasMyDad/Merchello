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
        Label = "Currency Code",
        Description = "Optional 3-letter ISO currency filter (e.g. USD, GBP).",
        SortOrder = 2)]
    public string? CurrencyCode { get; set; }
}
