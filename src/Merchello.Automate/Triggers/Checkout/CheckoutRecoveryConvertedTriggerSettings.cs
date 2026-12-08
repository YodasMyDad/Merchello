using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutRecoveryConvertedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Currency Code",
        Description = "Optional ISO 4217 currency code filter.",
        SortOrder = 1)]
    public string? CurrencyCode { get; set; }

    [Field(
        Label = "Minimum Order Total (Store Currency)",
        Description = "Optional minimum order total in canonical store currency.",
        SortOrder = 2)]
    public decimal? MinOrderTotalInStoreCurrency { get; set; }
}
