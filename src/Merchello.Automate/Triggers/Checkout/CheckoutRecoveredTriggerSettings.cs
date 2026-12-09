using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutRecoveredTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Currency Code",
        Description = "Optional ISO 4217 currency code filter (for example, GBP or USD).",
        SortOrder = 1)]
    public string? CurrencyCode { get; set; }

    [Field(
        Label = "Minimum Basket Total",
        Description = "Optional minimum basket total required to fire.",
        SortOrder = 2)]
    public decimal? MinBasketTotal { get; set; }
}
