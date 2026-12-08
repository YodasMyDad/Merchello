using Merchello.Automate.Triggers.Base;

namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    public string? PaymentProviderAlias { get; set; }
    public string? CurrencyCode { get; set; }
}
