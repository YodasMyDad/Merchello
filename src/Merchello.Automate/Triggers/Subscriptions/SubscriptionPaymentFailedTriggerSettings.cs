using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionPaymentFailedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Payment Provider",
        Description = "Optional payment provider filter. Leave as 'Any payment provider' to match all providers.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentProviderPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.PaymentProviderFilter,
        SortOrder = 1)]
    public string? PaymentProviderAlias { get; set; }
}
