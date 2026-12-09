using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Handlers;

/// <summary>
/// Provisions <see cref="Subscription"/> records when initial checkout payment settles on an invoice
/// containing recurring subscription line items (<see cref="Constants.ExtendedDataKeys.IsSubscription"/> = true).
/// Idempotent across PaymentCreated and PaymentCaptured notifications.
/// </summary>
[NotificationHandlerPriority(1550)]
public class SubscriptionCheckoutHandler(
    IInvoiceService invoiceService,
    ISubscriptionService subscriptionService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<SubscriptionCheckoutHandler> logger,
    ISavedPaymentMethodService? savedPaymentMethodService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        TryProvisionSubscriptionsAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken) =>
        TryProvisionSubscriptionsAsync(notification.Payment, cancellationToken);

    private async Task TryProvisionSubscriptionsAsync(
        Payment payment,
        CancellationToken ct)
    {
        var invoiceId = payment.InvoiceId;
        if (!payment.PaymentSuccess || invoiceId == Guid.Empty)
        {
            return;
        }

        // Never provision live subscriptions on uncaptured pre-authorizations; wait for PaymentCapturedNotification
        if (payment.CaptureStatus == PaymentCaptureStatus.Authorized)
        {
            return;
        }

        var rawProviderAlias = payment.PaymentProviderAlias?.Trim().ToLowerInvariant();
        if (rawProviderAlias is Constants.PaymentProviders.Aliases.GiftCard or Constants.PaymentProviders.Aliases.Zero)
        {
            return;
        }

        try
        {
            // Skip renewal invoices (already linked in merchelloSubscriptionInvoices) and already-provisioned invoices
            bool alreadyLinked;
            using (var checkScope = efCoreScopeProvider.CreateScope())
            {
                alreadyLinked = await checkScope.ExecuteWithContextAsync(async db =>
                    await db.SubscriptionInvoices.AsNoTracking().AnyAsync(si => si.InvoiceId == invoiceId, ct));
                checkScope.Complete();
            }

            if (alreadyLinked)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice == null || invoice.IsDeleted || invoice.IsCancelled || invoice.CustomerId == Guid.Empty)
            {
                return;
            }

            var subscriptionLines = (invoice.Orders ?? [])
                .SelectMany(o => o.LineItems ?? [])
                .Where(li => li.ProductId.HasValue && IsSubscriptionLineItem(li))
                .ToList();

            if (subscriptionLines.Count == 0)
            {
                return;
            }

            var effectiveProviderAlias = !string.IsNullOrWhiteSpace(rawProviderAlias)
                ? rawProviderAlias
                : Constants.PaymentProviders.Aliases.Manual;

            // Resolve customer's saved payment method for this provider if vaulted during or prior to checkout
            Guid? savedMethodId = null;
            string? providerCustomerId = null;
            string? providerPaymentMethodId = null;
            if (savedPaymentMethodService != null)
            {
                var methods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(invoice.CustomerId, ct);
                var matchingMethod = methods
                    .Where(m => string.Equals(m.ProviderAlias, effectiveProviderAlias, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(m => m.IsDefault)
                    .ThenByDescending(m => m.DateCreated)
                    .FirstOrDefault();

                if (matchingMethod != null)
                {
                    savedMethodId = matchingMethod.Id;
                    providerCustomerId = matchingMethod.ProviderCustomerId;
                    providerPaymentMethodId = matchingMethod.ProviderMethodId;
                }
            }

            // Fallback: when a new card was vaulted during this checkout request, SaveFromCheckoutAsync runs
            // immediately after ProcessPaymentAsync returns, so read VaultedMethodDetails directly off payment.PaymentResult.
            if (string.IsNullOrWhiteSpace(providerPaymentMethodId) &&
                payment.PaymentResult?.VaultedMethodDetails is { Success: true } vaultedDetails &&
                !string.IsNullOrWhiteSpace(vaultedDetails.ProviderMethodId))
            {
                providerPaymentMethodId = vaultedDetails.ProviderMethodId;
                providerCustomerId ??= vaultedDetails.ProviderCustomerId;
            }

            foreach (var line in subscriptionLines)
            {
                BillingInterval? interval = null;
                if (line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingInterval, out var intObj) &&
                    Enum.TryParse<BillingInterval>(intObj.UnwrapJsonElement()?.ToString(), ignoreCase: true, out var parsedInterval))
                {
                    interval = parsedInterval;
                }

                int? intervalCount = null;
                if (line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount, out var countObj) &&
                    int.TryParse(countObj.UnwrapJsonElement()?.ToString(), out var parsedCount) &&
                    parsedCount > 0)
                {
                    intervalCount = parsedCount;
                }

                int? trialDays = null;
                if (line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionTrialDays, out var trialObj) &&
                    int.TryParse(trialObj.UnwrapJsonElement()?.ToString(), out var parsedTrial) &&
                    parsedTrial > 0)
                {
                    trialDays = parsedTrial;
                }

                // Defer the gateway's first recurring charge when Period 1 was already paid on the initial invoice
                // (also preserving any configured trial days on top of the paid first period so customers are never double-billed).
                DateTime? firstBillingDateUtc = null;
                if (line.Amount > 0m)
                {
                    var nextPeriod = SubscriptionFactory.ComputeNextPeriodDate(
                        DateTime.UtcNow,
                        interval ?? BillingInterval.Monthly,
                        intervalCount ?? 1);
                    firstBillingDateUtc = trialDays is > 0
                        ? nextPeriod.AddDays(trialDays.Value)
                        : nextPeriod;
                }

                var created = await subscriptionService.CreateSubscriptionAsync(new CreateSubscriptionParameters
                {
                    CustomerId = invoice.CustomerId,
                    ProductId = line.ProductId!.Value,
                    PlanName = line.Name,
                    PaymentProviderAlias = effectiveProviderAlias,
                    CurrencyCode = invoice.CurrencyCode,
                    UnitAmount = line.Amount,
                    Quantity = Math.Max(1, line.Quantity),
                    BillingInterval = interval,
                    BillingIntervalCount = intervalCount,
                    TrialDays = trialDays,
                    InitialInvoiceId = invoice.Id,
                    StoreId = invoice.StoreId,
                    FirstBillingDateUtc = firstBillingDateUtc,
                    SavedPaymentMethodId = savedMethodId,
                    ProviderCustomerId = providerCustomerId,
                    ProviderPaymentMethodId = providerPaymentMethodId
                }, ct);

                if (!created.Success)
                {
                    logger.LogWarning(
                        "Failed to provision subscription for invoice {InvoiceId}, line item {LineItemId}: {Error}",
                        invoiceId,
                        line.Id,
                        string.Join("; ", created.Messages.Select(m => m.Message)));
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error provisioning subscriptions for paid invoice {InvoiceId}", invoiceId);
        }
    }

    private static bool IsSubscriptionLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var val))
        {
            return false;
        }

        var unwrapped = val.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
        };
    }
}
