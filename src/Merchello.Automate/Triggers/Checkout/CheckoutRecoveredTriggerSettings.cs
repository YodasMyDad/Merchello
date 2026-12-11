using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutRecoveredTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Currency",
        Description = "Optional currency filter. Leave as 'Any currency' to match all currencies.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CurrencyPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CurrencyFilter,
        SortOrder = 1)]
    public string? CurrencyCode { get; set; }

    [Field(
        Label = "Minimum Basket Total",
        Description = "Optional minimum basket total required to fire.",
        SortOrder = 2)]
    public decimal? MinBasketTotal { get; set; }
}
