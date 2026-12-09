using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Payments;

public sealed class PaymentRefundedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Payment Provider Alias",
        Description = "Optional payment provider alias filter (for example stripe, paypal, manual).",
        SortOrder = 1)]
    public string? PaymentProviderAlias { get; set; }

    [Field(
        Label = "Minimum Refund Amount (Store Currency)",
        Description = "Only fire when the refund amount in store currency is greater than or equal to this value.",
        SortOrder = 2)]
    public decimal? MinRefundAmountInStoreCurrency { get; set; }
}
