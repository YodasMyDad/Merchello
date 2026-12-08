using Merchello.Automate.Triggers.Base;

namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionRenewedTriggerSettings : MerchelloTriggerSettingsBase
{
    public string? PaymentProviderAlias { get; set; }
}
