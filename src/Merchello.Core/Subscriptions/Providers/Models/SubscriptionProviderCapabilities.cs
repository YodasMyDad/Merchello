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

    /// <summary>
    /// Whether the provider bills <see cref="CreateProviderSubscriptionRequest.ShippingAmount"/> with each renewal and
    /// implements <see cref="Interfaces.ISubscriptionPaymentProvider.UpdateSubscriptionRenewalAmountAsync"/>. When false,
    /// Merchello sends product and delivery as one price with quantity 1, so that the shopper still pays what was shown,
    /// and refuses later changes that need another amount.
    /// </summary>
    public bool SupportsRenewalShipping { get; init; }

    /// <summary>
    /// Whether the same create request can be sent again without a second subscription. When false, staff have to check the
    /// provider's own dashboard before a subscription with an unknown outcome is set up again.
    /// </summary>
    public bool SupportsSafeCreateRetry { get; init; }

    /// <summary>
    /// Whether <see cref="ProviderSubscriptionResult.RenewalTotal"/> is reported for an existing subscription. Merchello then
    /// compares it with its own price before it changes a quantity. For providers that know one price and no quantity.
    /// </summary>
    public bool ReportsRenewalTotal { get; init; }
}
