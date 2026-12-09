using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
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
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    ICurrencyService? currencyService = null)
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

            // Prefer the newly vaulted payment method from this checkout payment (if present)
            // so a new card entered at checkout is never overridden by an older default saved card.
            Guid? savedMethodId = null;
            string? providerCustomerId = null;
            string? providerPaymentMethodId = null;
            if (payment.PaymentResult?.VaultedMethodDetails is { Success: true } vaultedDetails &&
                !string.IsNullOrWhiteSpace(vaultedDetails.ProviderMethodId))
            {
                providerPaymentMethodId = vaultedDetails.ProviderMethodId;
                providerCustomerId = vaultedDetails.ProviderCustomerId;
            }

            if (savedPaymentMethodService != null)
            {
                var methods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(invoice.CustomerId, ct);
                if (!string.IsNullOrWhiteSpace(providerPaymentMethodId))
                {
                    var newlyVaultedMatch = methods.FirstOrDefault(m =>
                        string.Equals(m.ProviderAlias, effectiveProviderAlias, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(m.ProviderMethodId, providerPaymentMethodId, StringComparison.OrdinalIgnoreCase));
                    if (newlyVaultedMatch != null)
                    {
                        savedMethodId = newlyVaultedMatch.Id;
                        providerCustomerId ??= newlyVaultedMatch.ProviderCustomerId;
                    }
                }
                else
                {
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
            }

            var isTaxExempt = IsInvoiceTaxExempt(invoice);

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

                var recurringUnitAmount = line.Amount;
                var taxIncludedInRenewalAmount = false;
                if (line.IsTaxable && line.TaxRate > 0m && line.Amount > 0m)
                {
                    if (!isTaxExempt)
                    {
                        if (invoice.PricesIncludeTax)
                        {
                            // Gross-priced store: catalog unit price already embeds VAT
                            taxIncludedInRenewalAmount = true;
                        }
                        else
                        {
                            // Net-priced store: provision net + destination tax so recurring charges collect VAT/sales tax
                            var grossUnitAmount = line.Amount * (1m + (line.TaxRate / 100m));
                            recurringUnitAmount = RoundCurrency(grossUnitAmount, invoice.CurrencyCode);
                            taxIncludedInRenewalAmount = true;
                        }
                    }
                    else if (invoice.PricesIncludeTax)
                    {
                        // Gross-priced store + tax-exempt buyer: strip embedded VAT so renewals bill true net
                        var netUnitAmount = line.Amount / (1m + (line.TaxRate / 100m));
                        recurringUnitAmount = RoundCurrency(netUnitAmount, invoice.CurrencyCode);
                    }
                }

                var created = await subscriptionService.CreateSubscriptionAsync(new CreateSubscriptionParameters
                {
                    CustomerId = invoice.CustomerId,
                    ProductId = line.ProductId!.Value,
                    PlanName = line.Name,
                    PaymentProviderAlias = effectiveProviderAlias,
                    CurrencyCode = invoice.CurrencyCode,
                    UnitAmount = recurringUnitAmount,
                    Quantity = Math.Max(1, line.Quantity),
                    BillingInterval = interval,
                    BillingIntervalCount = intervalCount,
                    TrialDays = trialDays,
                    InitialInvoiceId = invoice.Id,
                    StoreId = invoice.StoreId,
                    FirstBillingDateUtc = firstBillingDateUtc,
                    SavedPaymentMethodId = savedMethodId,
                    ProviderCustomerId = providerCustomerId,
                    ProviderPaymentMethodId = providerPaymentMethodId,
                    TaxIncludedInRenewalAmount = taxIncludedInRenewalAmount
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

    private decimal RoundCurrency(decimal amount, string currencyCode) =>
        currencyService != null
            ? currencyService.Round(amount, currencyCode)
            : Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    private static bool IsInvoiceTaxExempt(Invoice invoice)
    {
        if (invoice.ExtendedData == null ||
            !invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
        };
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
