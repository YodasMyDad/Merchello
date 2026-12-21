namespace Merchello.Core.Subscriptions.Providers.Models;

/// <summary>
/// Capability descriptor returned by payment providers implementing <see cref="Interfaces.ISubscriptionPaymentProvider"/> (P5.1).
/// </summary>
public class SubscriptionProviderCapabilities
{
    public bool SupportsSubscriptions { get; init; } = true;
    public bool SupportsPause { get; init; }
    public bool SupportsQuantityChange { get; init; }
    public bool SupportsCustomerPortal { get; init; }
    public bool SupportsTrialPeriods { get; init; }
    public bool SupportsCancelAtPeriodEnd { get; init; } = true;
    public bool SupportsSkipNextBilling { get; init; }
    public bool SupportsPaymentMethodChange { get; init; }
}
