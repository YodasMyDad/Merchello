using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutRecoveryConvertedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Currency",
        Description = "Optional currency filter. Leave as 'Any currency' to match all currencies.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CurrencyPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CurrencyFilter,
        SortOrder = 1)]
    public string? CurrencyCode { get; set; }

    [Field(
        Label = "Minimum Order Total (Store Currency)",
        Description = "Optional minimum order total in canonical store currency.",
        SortOrder = 2)]
    public decimal? MinOrderTotalInStoreCurrency { get; set; }
}
