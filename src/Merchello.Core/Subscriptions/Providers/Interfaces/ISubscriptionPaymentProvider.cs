using Merchello.Core.Subscriptions.Providers.Models;

namespace Merchello.Core.Subscriptions.Providers.Interfaces;

/// <summary>
/// Companion capability interface for payment providers supporting provider-managed recurring billing (P5.1).
/// Keeps <see cref="Payments.Providers.Interfaces.IPaymentProvider"/> 100% non-breaking for third-party providers.
/// Implemented by Stripe, PayPal, and Braintree.
/// </summary>
public interface ISubscriptionPaymentProvider
{
    SubscriptionProviderCapabilities SubscriptionCapabilities { get; }

    Task<ProviderSubscriptionResult> CreateSubscriptionAsync(
        CreateProviderSubscriptionRequest request,
        CancellationToken ct = default);

    Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId,
        bool cancelAtPeriodEnd = true,
        string? reason = null,
        CancellationToken ct = default);

    Task<ProviderSubscriptionResult> PauseSubscriptionAsync(
        string providerSubscriptionId,
        DateTime? resumeAtUtc = null,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderSubscriptionResult.Failed("This payment provider does not support pausing subscriptions."));

    Task<ProviderSubscriptionResult> ResumeSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderSubscriptionResult.Failed("This payment provider does not support resuming subscriptions."));

    Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId,
        int quantity,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderSubscriptionResult.Failed("This payment provider does not support updating subscription quantity."));

    /// <summary>
    /// Updates seat/unit quantity on a remote subscription, supplying the per-unit price for gateways
    /// (such as Braintree) that store total recurring price rather than a separate quantity field.
    /// </summary>
    Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId,
        int quantity,
        decimal? unitAmount,
        CancellationToken ct = default) =>
        UpdateSubscriptionQuantityAsync(providerSubscriptionId, quantity, ct);

    /// <summary>
    /// Sets the amount of every following renewal of a subscription that charges delivery: product, quantity and delivery
    /// together. Nothing is charged or credited for the current period. Return
    /// <see cref="ProviderSubscriptionResult.ApprovalRedirectUrl"/> and the new
    /// <see cref="ProviderSubscriptionResult.ProviderPlanId"/> when the buyer has to approve the change first.
    /// </summary>
    Task<ProviderSubscriptionResult> UpdateSubscriptionRenewalAmountAsync(
        UpdateProviderSubscriptionAmountRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderSubscriptionResult.Failed("This payment provider does not support changing the renewal amount."));

    Task<ProviderSubscriptionResult> GetProviderSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderSubscriptionResult.Failed("This payment provider does not support fetching remote subscriptions."));

    Task<ProviderPortalSessionResult> CreateCustomerPortalSessionAsync(
        string providerCustomerId,
        string returnUrl,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderPortalSessionResult.Failed("This payment provider does not offer a hosted billing portal."));

    /// <summary>
    /// Advances/defers the next billing charge to <paramref name="nextBillingDateUtc"/> to skip one delivery cycle.
    /// </summary>
    Task<ProviderSubscriptionResult> SkipNextBillingAsync(
        string providerSubscriptionId,
        DateTime nextBillingDateUtc,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderSubscriptionResult.Failed("This payment provider does not support skipping the next billing cycle."));

    /// <summary>
    /// Switches the default vaulted payment method used for future renewals of an active subscription.
    /// </summary>
    Task<ProviderSubscriptionResult> UpdateSubscriptionPaymentMethodAsync(
        string providerSubscriptionId,
        string providerPaymentMethodId,
        CancellationToken ct = default) =>
        Task.FromResult(ProviderSubscriptionResult.Failed("This payment provider does not support switching payment methods in-app."));
}
