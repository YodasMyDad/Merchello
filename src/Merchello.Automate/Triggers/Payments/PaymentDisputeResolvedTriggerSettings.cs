using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Payments;

public sealed class PaymentDisputeResolvedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Payment Provider Alias",
        Description = "Optional payment provider alias filter (for example, stripe or paypal).",
        SortOrder = 1)]
    public string? PaymentProviderAlias { get; set; }

    [Field(
        Label = "Outcome",
        Description = "Optional resolution outcome filter (for example, won or lost).",
        SortOrder = 2)]
    public string? Outcome { get; set; }
}
