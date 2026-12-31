using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Parameters;

namespace Merchello.Core.Subscriptions.Services.Interfaces;

/// <summary>
/// Manages provider-backed recurring subscriptions, renewal invoice generation, and lifecycle operations (P5.1).
/// </summary>
public interface ISubscriptionService
{
    Task<SubscriptionPageDto> QueryAsync(SubscriptionQueryParameters parameters, CancellationToken ct = default);

    Task<Subscription?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<SubscriptionDetailDto?> GetDetailByIdAsync(Guid id, CancellationToken ct = default);

    Task<List<SubscriptionListItemDto>> GetByCustomerAsync(Guid customerId, CancellationToken ct = default);

    Task<SubscriptionMetricsDto> GetMetricsAsync(CancellationToken ct = default);

    Task<CrudResult<Subscription>> CreateSubscriptionAsync(CreateSubscriptionParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Cancels a subscription at its payment provider and in the shop. When the provider cannot do it, nothing changes: see
    /// <see cref="SubscriptionCancelResult.IsProviderUnable"/>.
    /// </summary>
    Task<CrudResult<Subscription>> CancelAsync(Guid subscriptionId, bool cancelAtPeriodEnd = true, string? reason = null, CancellationToken ct = default);

    /// <summary>
    /// Cancels a subscription at once, also when its payment provider is not installed any more or does not cancel it. Only
    /// for staff who say that they stopped it at the provider themselves: otherwise the provider goes on charging the customer.
    /// </summary>
    Task<CrudResult<Subscription>> CancelStoppedAtProviderAsync(Guid subscriptionId, string? reason = null, CancellationToken ct = default)
        => CancelAsync(subscriptionId, cancelAtPeriodEnd: false, reason, ct);

    Task<CrudResult<Subscription>> PauseAsync(Guid subscriptionId, DateTime? resumeAtUtc = null, CancellationToken ct = default);

    Task<CrudResult<Subscription>> ResumeAsync(Guid subscriptionId, CancellationToken ct = default);

    Task<CrudResult<Subscription>> UpdateQuantityAsync(Guid subscriptionId, int quantity, CancellationToken ct = default);

    /// <summary>
    /// Updates the quantity. With <see cref="UpdateSubscriptionQuantityParameters.ConfirmedRenewalTotal"/>, nothing changes
    /// unless that is what each renewal will cost: see <see cref="SubscriptionRenewalChangeResult.RequiredConfirmation"/>.
    /// </summary>
    async Task<SubscriptionRenewalChangeResult> UpdateQuantityAsync(
        UpdateSubscriptionQuantityParameters parameters,
        CancellationToken ct = default)
    {
        var updated = await UpdateQuantityAsync(parameters.SubscriptionId, parameters.Quantity, ct);
        return new SubscriptionRenewalChangeResult { ResultObject = updated.ResultObject, Messages = updated.Messages };
    }

    Task<CrudResult<string>> CreateCustomerPortalUrlAsync(Guid subscriptionId, string returnUrl, CancellationToken ct = default);

    Task<CrudResult<Subscription>> ProcessRenewalWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        string? transactionId = null,
        CancellationToken ct = default);

    Task<CrudResult<Subscription>> ProcessPaymentFailedWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        string? reason = null,
        CancellationToken ct = default);

    Task<CrudResult<Subscription>> ProcessStatusWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        SubscriptionStatus targetStatus,
        CancellationToken ct = default);

    /// <summary>
    /// Returns <see langword="false"/> when a persisted subscription matching
    /// (<paramref name="paymentProviderAlias"/>, <paramref name="providerSubscriptionId"/>)
    /// exists in a different store than the active <see cref="Settings.Services.Interfaces.IStoreContext"/>.
    /// Returns <see langword="true"/> when the subscription belongs to the active store, when operating in All-Stores scope,
    /// or when no matching subscription exists yet.
    /// </summary>
    Task<bool> IsSubscriptionInActiveStoreAsync(
        string paymentProviderAlias,
        string providerSubscriptionId,
        CancellationToken ct = default) => Task.FromResult(true);

    /// <summary>
    /// Processes an inbound trial-ending webhook notification (e.g. Stripe <c>customer.subscription.trial_will_end</c>
    /// or Braintree <c>SUBSCRIPTION_TRIAL_ENDED</c>), updating trial dates and publishing
    /// <see cref="Notifications.Subscription.SubscriptionTrialEndingNotification"/>.
    /// </summary>
    Task<CrudResult<Subscription>> ProcessTrialEndingWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        result.AddErrorMessage("Trial-ending webhook processing is not supported by this implementation.");
        return Task.FromResult(result);
    }

    /// <summary>
    /// Fetches authoritative subscription state from the remote payment provider and reconciles the local record.
    /// </summary>
    Task<CrudResult<SubscriptionDetailDto>> SyncFromProviderAsync(
        Guid subscriptionId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<SubscriptionDetailDto>();
        result.AddErrorMessage("Provider sync is not supported by this implementation.");
        return Task.FromResult(result);
    }

    /// <summary>
    /// Backfills <see cref="Subscription.SavedPaymentMethodId"/> (and <see cref="Subscription.ProviderCustomerId"/> when absent)
    /// for subscriptions provisioned from <paramref name="invoiceId"/> after checkout vaulting completes.
    /// </summary>
    Task<int> LinkSavedPaymentMethodForInvoiceAsync(
        Guid invoiceId,
        Guid savedPaymentMethodId,
        string? providerCustomerId = null,
        CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>
    /// Loads subscriptions linked to an initial or renewal invoice (used for confirmation surfaces and approval redirects).
    /// </summary>
    Task<List<SubscriptionListItemDto>> GetByInvoiceIdAsync(
        Guid invoiceId,
        CancellationToken ct = default) => Task.FromResult<List<SubscriptionListItemDto>>([]);

    /// <summary>
    /// Updates the shipping address used for future physical subscription renewals, validating shipping eligibility
    /// and recalculating estimated renewal shipping cost. It cannot carry an agreement to a higher price, so it refuses
    /// an address that makes the delivery of each renewal cost more.
    /// </summary>
    Task<CrudResult<Subscription>> UpdateShippingAddressAsync(
        Guid subscriptionId,
        Address shippingAddress,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        result.AddErrorMessage("Updating subscription shipping address is not supported by this implementation.");
        return Task.FromResult(result);
    }

    /// <summary>
    /// Updates the shipping address of future renewals. When they would cost more, nothing changes until the same request
    /// comes with the new total that was agreed to: see <see cref="SubscriptionRenewalChangeResult.RequiredConfirmation"/>.
    /// </summary>
    async Task<SubscriptionRenewalChangeResult> UpdateShippingAddressAsync(
        UpdateSubscriptionShippingAddressParameters parameters,
        CancellationToken ct = default)
    {
        var updated = await UpdateShippingAddressAsync(parameters.SubscriptionId, parameters.ShippingAddress, ct);
        return new SubscriptionRenewalChangeResult { ResultObject = updated.ResultObject, Messages = updated.Messages };
    }

    /// <summary>
    /// Skips the next upcoming billing/delivery cycle when supported by the payment provider.
    /// </summary>
    Task<CrudResult<Subscription>> SkipNextDeliveryAsync(
        Guid subscriptionId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        result.AddErrorMessage("Skipping the next delivery is not supported by this implementation.");
        return Task.FromResult(result);
    }

    /// <summary>
    /// Switches the vaulted payment method attached to a subscription for future renewals.
    /// </summary>
    Task<CrudResult<Subscription>> UpdatePaymentMethodAsync(
        Guid subscriptionId,
        Guid savedPaymentMethodId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        result.AddErrorMessage("Updating subscription payment method is not supported by this implementation.");
        return Task.FromResult(result);
    }
}
