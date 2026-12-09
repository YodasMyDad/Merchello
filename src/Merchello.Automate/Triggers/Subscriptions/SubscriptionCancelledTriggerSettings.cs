using Merchello.Automate.Triggers.Base;

namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionCancelledTriggerSettings : MerchelloTriggerSettingsBase
{
    public string? PaymentProviderAlias { get; set; }
}
