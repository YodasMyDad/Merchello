using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.GiftCards;

public sealed class GiftCardRedeemedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Redeemed Amount",
        Description = "Optional minimum redemption amount to trigger on.",
        SortOrder = 1)]
    public decimal? MinimumAmount { get; set; }

    [Field(
        Label = "Only When Depleted",
        Description = "When checked, only triggers when the gift card balance reaches zero.",
        SortOrder = 2)]
    public bool OnlyWhenDepleted { get; set; }
}
