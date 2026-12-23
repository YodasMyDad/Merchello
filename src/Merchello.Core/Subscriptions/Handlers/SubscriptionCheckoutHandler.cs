using System.Collections.Immutable;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Handlers;

/// <summary>
/// Provisions <see cref="Subscription"/> records when initial checkout payment settles on an invoice
/// containing recurring subscription line items (<see cref="Constants.ExtendedDataKeys.IsSubscription"/> = true).
/// Idempotent across PaymentCreated and PaymentCaptured notifications.
/// An order held for a late or second payment starts nothing until staff release it.
/// </summary>
[NotificationHandlerPriority(1550)]
public class SubscriptionCheckoutHandler(
    IInvoiceService invoiceService,
    ISubscriptionService subscriptionService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<SubscriptionCheckoutHandler> logger,
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    ICurrencyService? currencyService = null,
    ITaxService? taxService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IPaymentService? paymentService = null,
    IShippingCostResolver? shippingCostResolver = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>
{
    private const string HeldVaultedMethodKey = "HeldSubscriptionPaymentMethod";

    private static readonly SemaphoreSlim[] InvoiceProvisioningLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly AsyncLocal<ImmutableHashSet<int>?> HeldProvisioningStripes = new();
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        TryProvisionSubscriptionsAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken) =>
        TryProvisionSubscriptionsAsync(notification.Payment, cancellationToken);

    /// <summary>
    /// Starts the subscriptions that waited for staff to release an order held for a late or second payment.
    /// </summary>
    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        if (!LatePaymentHandler.IsReleaseOfLatePaymentHold(notification))
        {
            return;
        }

        try
        {
            var invoice = await invoiceService.GetInvoiceAsync(notification.Order.InvoiceId, cancellationToken);
            var payment = invoice?.Payments?
                .Where(p => p.PaymentSuccess &&
                            p.PaymentType == PaymentType.Payment &&
                            p.CaptureStatus == PaymentCaptureStatus.Captured)
                .OrderBy(p => IsGiftCard(p.PaymentProviderAlias))
                .ThenByDescending(p => p.DateCreated)
                .FirstOrDefault();
            if (payment == null)
            {
                return;
            }

            payment.PaymentResult ??= RestoreVaultedMethod(invoice!, payment);
            await TryProvisionSubscriptionsAsync(payment, cancellationToken);
            if (invoice!.ExtendedData.ContainsKey(HeldVaultedMethodKey) &&
                invoice.Orders?.Any(LatePaymentHandler.IsHeldForLatePayment) != true)
            {
                await invoiceService.UpdateExtendedDataPropertyAsync(invoice.Id, HeldVaultedMethodKey, null, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error starting subscriptions for released order {OrderId}", notification.Order.Id);
        }
    }

    private async Task TryProvisionSubscriptionsAsync(
        Payment payment,
        CancellationToken ct)
    {
        var invoiceId = payment.InvoiceId;
        if (!payment.PaymentSuccess || invoiceId == Guid.Empty)
        {
            return;
        }

        // Only provision subscriptions on settled, captured primary payments (never refunds, pre-auths, pending, or voided)
        if (payment.PaymentType != PaymentType.Payment || payment.CaptureStatus != PaymentCaptureStatus.Captured)
        {
            return;
        }

        var rawProviderAlias = payment.PaymentProviderAlias?.Trim().ToLowerInvariant();
        if (rawProviderAlias == Constants.PaymentProviders.Aliases.Zero)
        {
            return;
        }

        try
        {
            await ExecuteInvoiceLockedAsync(invoiceId, () => ProvisionSubscriptionsCoreAsync(payment, rawProviderAlias, ct), ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error provisioning subscriptions for paid invoice {InvoiceId}", invoiceId);
        }
    }

    private async Task ProvisionSubscriptionsCoreAsync(
        Payment payment,
        string? rawProviderAlias,
        CancellationToken ct)
    {
        var invoiceId = payment.InvoiceId;

        // Load existing SubscriptionInvoice links inside the per-invoice lock so concurrent
        // PaymentCreated + PaymentCaptured notifications cannot double-provision and partial
        // multi-line failures can cleanly retry unprovisioned lines.
        List<(string? ProviderInvoiceId, Guid ProductId, Dictionary<string, object>? ExtendedData)> existingLinks;
        using (var checkScope = efCoreScopeProvider.CreateScope())
        {
            var rows = await checkScope.ExecuteWithContextAsync(async db =>
                await db.SubscriptionInvoices
                    .AsNoTracking()
                    .Where(si => si.InvoiceId == invoiceId)
                    .Select(si => new
                    {
                        si.ProviderInvoiceId,
                        ProductId = si.Subscription != null ? si.Subscription.ProductId : Guid.Empty,
                        ExtendedData = si.Subscription != null ? si.Subscription.ExtendedData : null
                    })
                    .ToListAsync(ct));
            checkScope.Complete();
            existingLinks = rows.Select(r => (r.ProviderInvoiceId, r.ProductId, r.ExtendedData)).ToList();
        }

        // Skip renewal invoices (linked with a gateway ProviderInvoiceId from renewal webhooks)
        if (existingLinks.Any(l => !string.IsNullOrWhiteSpace(l.ProviderInvoiceId)))
        {
            return;
        }

        var provisionedLineItemIds = new HashSet<Guid>();
        var legacyProvisionedByProduct = new Dictionary<Guid, int>();
        foreach (var (_, productId, extendedData) in existingLinks)
        {
            if (extendedData != null &&
                extendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionInitialLineItemId, out var rawLineId) &&
                Guid.TryParse(rawLineId.UnwrapJsonElement()?.ToString(), out var parsedLineId) &&
                parsedLineId != Guid.Empty)
            {
                provisionedLineItemIds.Add(parsedLineId);
            }
            else if (productId != Guid.Empty)
            {
                legacyProvisionedByProduct[productId] = legacyProvisionedByProduct.GetValueOrDefault(productId) + 1;
            }
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null || invoice.IsDeleted || invoice.IsCancelled || invoice.CustomerId == Guid.Empty)
        {
            return;
        }

        // Verify the invoice is actually settled (InvoicePaymentStatus.Paid) before provisioning recurring billing.
        // Never provision subscriptions on partial payments or split-tender invoices whose balance is still unpaid.
        if (!IsInvoiceSettledAsPaid(invoice, payment))
        {
            logger.LogDebug(
                "Skipping subscription provisioning for invoice {InvoiceId}: invoice is not fully Paid yet.",
                invoiceId);
            return;
        }

        var subscriptionLineEntries = (invoice.Orders ?? [])
            .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, Line: li)))
            .Where(x => x.Line.ProductId.HasValue && IsSubscriptionLineItem(x.Line))
            .ToList();

        if (subscriptionLineEntries.Any(x => LatePaymentHandler.IsHeldForLatePayment(x.Order)))
        {
            await KeepVaultedMethodForReleaseAsync(payment, ct);
            subscriptionLineEntries.RemoveAll(x => LatePaymentHandler.IsHeldForLatePayment(x.Order));
            logger.LogInformation(
                "Subscriptions on invoice {InvoiceId} wait until staff release the order: it is on hold for a late or second payment.",
                invoiceId);
        }

        if (subscriptionLineEntries.Count == 0)
        {
            return;
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var enableCrossBorderDynamicVat = false;
        var homeCountry = Constants.FallbackCountryCode;
        string? websiteUrl = null;
        if (storeSettingsService != null)
        {
            try
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                enableCrossBorderDynamicVat = runtime.Merchello.EnableCrossBorderDynamicVat;
                homeCountry = !string.IsNullOrWhiteSpace(runtime.Merchello.HomeTaxCountryCode)
                    ? runtime.Merchello.HomeTaxCountryCode
                    : (runtime.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode);
                websiteUrl = runtime.Merchello.Store.WebsiteUrl;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Unable to read store settings while provisioning subscriptions for invoice {InvoiceId}.", invoiceId);
            }
        }

        string? subscriptionReturnUrl = null;
        if (!string.IsNullOrWhiteSpace(websiteUrl))
        {
            var candidateUrl = StoreUrlHelper.BuildOriginRootUrl(websiteUrl, "/account?tab=subscriptions");
            if (Uri.TryCreate(candidateUrl, UriKind.Absolute, out var parsedUri) &&
                (parsedUri.Scheme == Uri.UriSchemeHttps || parsedUri.Scheme == Uri.UriSchemeHttp))
            {
                subscriptionReturnUrl = parsedUri.AbsoluteUri;
            }
        }

        var isTaxExempt = IsInvoiceTaxExempt(invoice);
        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        if (invoice.PricesIncludeTax && (isTaxExempt || enableCrossBorderDynamicVat) && taxService != null)
        {
            var groupIds = subscriptionLineEntries
                .Select(x => x.Line)
                .Where(li => li.IsTaxable && li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                .Select(li => li.TaxGroupId!.Value)
                .Distinct()
                .ToList();
            if (groupIds.Count > 0)
            {
                homeTaxRatesByGroup = new Dictionary<Guid, decimal>(groupIds.Count);
                foreach (var groupId in groupIds)
                {
                    homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, ct);
                }
            }
        }

        // When a GiftCard payment settles an invoice to Paid, look for an already-captured vaulted primary
        // payment (e.g. $0 Stripe/PayPal/Braintree vault payment) on invoice.Payments so subscriptions are
        // provisioned with the vaulted provider instead of skipped. Pure gift-card-only invoices still skip.
        string effectiveProviderAlias;
        Payment vaultSourcePayment = payment;
        if (rawProviderAlias == Constants.PaymentProviders.Aliases.GiftCard)
        {
            var vaultedPrimaryPayment = (invoice.Payments ?? [])
                .Where(p => p.PaymentSuccess &&
                            p.PaymentType == PaymentType.Payment &&
                            p.CaptureStatus == PaymentCaptureStatus.Captured &&
                            !string.IsNullOrWhiteSpace(p.PaymentProviderAlias) &&
                            p.PaymentProviderAlias.Trim().ToLowerInvariant() is not (Constants.PaymentProviders.Aliases.GiftCard or Constants.PaymentProviders.Aliases.Zero))
                .OrderByDescending(p => p.PaymentResult?.VaultedMethodDetails is { Success: true })
                .ThenByDescending(p => p.PaymentProviderAlias!.Trim().ToLowerInvariant() is "stripe" or "paypal" or "braintree")
                .ThenByDescending(p => p.DateCreated)
                .FirstOrDefault();

            if (vaultedPrimaryPayment == null)
            {
                logger.LogDebug(
                    "Skipping subscription provisioning for gift-card-settled invoice {InvoiceId}: no captured vaulted primary payment found.",
                    invoiceId);
                return;
            }

            effectiveProviderAlias = vaultedPrimaryPayment.PaymentProviderAlias!.Trim().ToLowerInvariant();
            vaultSourcePayment = vaultedPrimaryPayment;
        }
        else
        {
            effectiveProviderAlias = !string.IsNullOrWhiteSpace(rawProviderAlias)
                ? rawProviderAlias
                : Constants.PaymentProviders.Aliases.Manual;
        }

        // Prefer the newly vaulted payment method from this checkout payment (if present)
        // so a new card entered at checkout is never overridden by an older default saved card.
        Guid? savedMethodId = null;
        string? providerCustomerId = null;
        string? providerPaymentMethodId = null;
        if (vaultSourcePayment.PaymentResult?.VaultedMethodDetails is { Success: true } vaultedDetails &&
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

        foreach (var (owningOrder, line) in subscriptionLineEntries)
        {
            if (provisionedLineItemIds.Contains(line.Id))
            {
                continue;
            }

            if (line.ProductId.HasValue &&
                legacyProvisionedByProduct.TryGetValue(line.ProductId.Value, out var legacyRemaining) &&
                legacyRemaining > 0)
            {
                legacyProvisionedByProduct[line.ProductId.Value] = legacyRemaining - 1;
                continue;
            }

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

            var sellingPlanId = line.GetSellingPlanId();
            var lineProviderPlanKey = effectiveProviderAlias switch
            {
                "stripe" => Constants.ExtendedDataKeys.SubscriptionStripePriceId,
                "paypal" => Constants.ExtendedDataKeys.SubscriptionPayPalPlanId,
                "braintree" => Constants.ExtendedDataKeys.SubscriptionBraintreePlanId,
                _ => null
            };
            string? lineProviderPlanId = null;
            if (lineProviderPlanKey != null &&
                line.ExtendedData.TryGetValue(lineProviderPlanKey, out var rawPlanOverride))
            {
                var strOverride = rawPlanOverride.UnwrapJsonElement()?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(strOverride))
                {
                    lineProviderPlanId = strOverride;
                }
            }

            var isDigitalLine = line.ExtendedData.TryGetValue("IsDigital", out var rawDigital) &&
                                rawDigital.UnwrapJsonElement() is true or "true" or "True";

            // Defer the gateway's first recurring charge when Period 1 was already paid on the initial invoice
            // (also preserving any configured trial days on top of the paid first period so customers are never double-billed).
            // For $0 upfront free trials (line.Amount == 0m), firstBillingDateUtc stays null so the gateway runs a real Trialing period.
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

            // For $0 upfront free trials, resolve the post-trial recurring unit amount from ExtendedData
            // (converted to invoice presentment currency at invoice creation) instead of line.Amount ($0).
            var baseRecurringUnitAmount = line.Amount > 0m
                ? line.Amount
                : (line.GetSubscriptionRecurringPresentmentUnitAmount()
                   ?? line.GetSubscriptionRecurringUnitAmount()
                   ?? line.OriginalAmount
                   ?? 0m);

            var effectiveLineTaxRate = line.TaxRate;
            if (line.IsTaxable &&
                !isTaxExempt &&
                line.Amount == 0m &&
                effectiveLineTaxRate <= 0m &&
                line.TaxGroupId.HasValue &&
                taxService != null &&
                !string.IsNullOrWhiteSpace(invoice.ShippingAddress?.CountryCode))
            {
                // External tax providers (Stripe Tax, Avalara, TaxJar) return 0% tax on $0 upfront trial lines;
                // fall back to catalog destination tax rate so future recurring charges collect accurate tax.
                effectiveLineTaxRate = await taxService.GetApplicableRateAsync(
                    line.TaxGroupId.Value,
                    invoice.ShippingAddress.CountryCode,
                    invoice.ShippingAddress.CountyState?.RegionCode,
                    ct);
            }

            var recurringUnitAmount = baseRecurringUnitAmount;
            var taxIncludedInRenewalAmount = false;
            if (line.IsTaxable && baseRecurringUnitAmount > 0m)
            {
                if (line.GetPricesIncludeTax(invoice.PricesIncludeTax))
                {
                    var embeddedHomeRate = line.TaxGroupId.HasValue &&
                                           homeTaxRatesByGroup != null &&
                                           homeTaxRatesByGroup.TryGetValue(line.TaxGroupId.Value, out var resolvedHomeRate) &&
                                           resolvedHomeRate > 0m
                        ? resolvedHomeRate
                        : (effectiveLineTaxRate > 0m ? effectiveLineTaxRate : 0m);

                    if (isTaxExempt)
                    {
                        // Gross-priced store + tax-exempt buyer: strip embedded HOME VAT (not destination line.TaxRate)
                        if (embeddedHomeRate > 0m)
                        {
                            var netUnitAmount = baseRecurringUnitAmount / (1m + (embeddedHomeRate / 100m));
                            recurringUnitAmount = RoundCurrency(netUnitAmount, invoice.CurrencyCode);
                        }
                    }
                    else if (enableCrossBorderDynamicVat)
                    {
                        // Gross-priced store + cross-border dynamic VAT: strip home VAT then reapply destination VAT
                        var baseNet = embeddedHomeRate > 0m
                            ? baseRecurringUnitAmount / (1m + (embeddedHomeRate / 100m))
                            : baseRecurringUnitAmount;
                        if (effectiveLineTaxRate > 0m)
                        {
                            recurringUnitAmount = RoundCurrency(baseNet * (1m + (effectiveLineTaxRate / 100m)), invoice.CurrencyCode);
                            taxIncludedInRenewalAmount = true;
                        }
                        else
                        {
                            recurringUnitAmount = RoundCurrency(baseNet, invoice.CurrencyCode);
                            taxIncludedInRenewalAmount = false;
                        }
                    }
                    else if (effectiveLineTaxRate > 0m)
                    {
                        // Standard gross-priced store: catalog unit price already embeds VAT
                        taxIncludedInRenewalAmount = true;
                    }
                }
                else if (!isTaxExempt && effectiveLineTaxRate > 0m)
                {
                    // Net-priced store: provision net + destination tax so recurring charges collect VAT/sales tax
                    var grossUnitAmount = baseRecurringUnitAmount * (1m + (effectiveLineTaxRate / 100m));
                    recurringUnitAmount = RoundCurrency(grossUnitAmount, invoice.CurrencyCode);
                    taxIncludedInRenewalAmount = true;
                }
            }

            var initialShippingCost = !isDigitalLine
                ? await ResolveInitialSubscriptionShippingCostAsync(invoice, owningOrder, line, ct)
                : null;

            var created = await subscriptionService.CreateSubscriptionAsync(new CreateSubscriptionParameters
            {
                CustomerId = invoice.CustomerId,
                ProductId = line.ProductId!.Value,
                SellingPlanId = sellingPlanId,
                PlanName = line.Name,
                ProviderPlanId = lineProviderPlanId,
                PaymentProviderAlias = effectiveProviderAlias,
                CurrencyCode = invoice.CurrencyCode,
                UnitAmount = recurringUnitAmount,
                Quantity = Math.Max(1, line.Quantity),
                BillingInterval = interval,
                BillingIntervalCount = intervalCount,
                TrialDays = trialDays,
                InitialInvoiceId = invoice.Id,
                InitialLineItemId = line.Id,
                StoreId = invoice.StoreId,
                FirstBillingDateUtc = firstBillingDateUtc,
                SavedPaymentMethodId = savedMethodId,
                ProviderCustomerId = providerCustomerId,
                ProviderPaymentMethodId = providerPaymentMethodId,
                ReturnUrl = subscriptionReturnUrl,
                CancelUrl = subscriptionReturnUrl,
                TaxIncludedInRenewalAmount = taxIncludedInRenewalAmount,
                WarehouseId = owningOrder.WarehouseId != Guid.Empty ? owningOrder.WarehouseId : null,
                ShippingOptionId = owningOrder.ShippingOptionId != Guid.Empty ? owningOrder.ShippingOptionId : null,
                ShippingProviderKey = owningOrder.ShippingProviderKey,
                ShippingServiceCode = owningOrder.ShippingServiceCode,
                ShippingServiceName = owningOrder.ShippingServiceName,
                ShippingAddress = !isDigitalLine ? CloneAddress(invoice.ShippingAddress) : null,
                InitialShippingCost = initialShippingCost
            }, ct);

            if (created.Success)
            {
                provisionedLineItemIds.Add(line.Id);
            }
            else
            {
                logger.LogWarning(
                    "Failed to provision subscription for invoice {InvoiceId}, line item {LineItemId}: {Error}",
                    invoiceId,
                    line.Id,
                    string.Join("; ", created.Messages.Select(m => m.Message)));
            }
        }
    }

    /// <summary>
    /// The card saved with a payment is only known while the payment is being recorded, so keep it for the release.
    /// </summary>
    private async Task KeepVaultedMethodForReleaseAsync(Payment payment, CancellationToken ct)
    {
        if (payment.PaymentResult?.VaultedMethodDetails is { Success: true } method &&
            !string.IsNullOrWhiteSpace(method.ProviderMethodId))
        {
            await invoiceService.UpdateExtendedDataPropertyAsync(
                payment.InvoiceId,
                HeldVaultedMethodKey,
                JsonSerializer.Serialize(new HeldVaultedMethod(payment.Id, method.ProviderMethodId, method.ProviderCustomerId)),
                ct);
        }
    }

    private static PaymentResult? RestoreVaultedMethod(Invoice invoice, Payment payment)
    {
        if (!invoice.ExtendedData.TryGetValue(HeldVaultedMethodKey, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json ||
            JsonSerializer.Deserialize<HeldVaultedMethod>(json) is not { } held ||
            held.PaymentId != payment.Id)
        {
            return null;
        }

        return new PaymentResult
        {
            Success = true,
            VaultedMethodDetails = new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = held.ProviderMethodId,
                ProviderCustomerId = held.ProviderCustomerId
            }
        };
    }

    private static bool IsGiftCard(string? providerAlias) =>
        string.Equals(providerAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase);

    private sealed record HeldVaultedMethod(Guid PaymentId, string ProviderMethodId, string? ProviderCustomerId);

    private static async Task ExecuteInvoiceLockedAsync(
        Guid invoiceId,
        Func<Task> action,
        CancellationToken ct)
    {
        var stripe = (invoiceId.GetHashCode() & int.MaxValue) % InvoiceProvisioningLocks.Length;
        var held = HeldProvisioningStripes.Value;
        if (held != null && held.Contains(stripe))
        {
            await action();
            return;
        }

        var semaphore = InvoiceProvisioningLocks[stripe];
        await semaphore.WaitAsync(ct);
        var previous = HeldProvisioningStripes.Value;
        HeldProvisioningStripes.Value = (previous ?? ImmutableHashSet<int>.Empty).Add(stripe);
        try
        {
            await action();
        }
        finally
        {
            HeldProvisioningStripes.Value = previous;
            semaphore.Release();
        }
    }

    private bool IsInvoiceSettledAsPaid(Invoice invoice, Payment triggeringPayment)
    {
        var effectivePayments = (invoice.Payments ?? []).ToList();
        if (triggeringPayment.Id == Guid.Empty || !effectivePayments.Any(p => p.Id == triggeringPayment.Id))
        {
            effectivePayments.Add(triggeringPayment);
        }

        if (paymentService != null)
        {
            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = effectivePayments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            });
            return paymentStatus.Status == InvoicePaymentStatus.Paid;
        }

        // Fallback when optional IPaymentService is not supplied in lightweight unit tests
        var totalPaid = effectivePayments
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount);
        var totalRefunded = effectivePayments
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
            .Sum(p => Math.Abs(p.Amount));

        var netPaid = RoundCurrency(totalPaid - totalRefunded, invoice.CurrencyCode);
        var roundedTotal = RoundCurrency(invoice.Total, invoice.CurrencyCode);
        return roundedTotal <= 0m || netPaid >= roundedTotal;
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

    private static Address? CloneAddress(Address? source)
    {
        if (source == null ||
            (string.IsNullOrWhiteSpace(source.AddressOne) &&
             string.IsNullOrWhiteSpace(source.TownCity) &&
             string.IsNullOrWhiteSpace(source.CountryCode)))
        {
            return null;
        }

        return new Address
        {
            Name = source.Name,
            Company = source.Company,
            AddressOne = source.AddressOne,
            AddressTwo = source.AddressTwo,
            TownCity = source.TownCity,
            CountyState = source.CountyState != null
                ? new CountyState { Name = source.CountyState.Name, RegionCode = source.CountyState.RegionCode }
                : new CountyState(),
            Country = source.Country,
            CountryCode = source.CountryCode,
            PostalCode = source.PostalCode,
            Email = source.Email,
            Phone = source.Phone
        };
    }

    private async Task<decimal?> ResolveInitialSubscriptionShippingCostAsync(
        Invoice invoice,
        Order owningOrder,
        LineItem subscriptionLine,
        CancellationToken ct)
    {
        var physicalLineCount = (owningOrder.LineItems ?? [])
            .Count(li => li.LineItemType is LineItemType.Product or LineItemType.Custom && !IsDigitalLineItem(li));

        if (physicalLineCount <= 1)
        {
            return owningOrder.ShippingCost > 0m ? owningOrder.ShippingCost : null;
        }

        // Multi-item order: never duplicate combined multi-item shipping onto a single subscription line;
        // re-quote single-item flat-rate shipping for the subscription line's own weight/destination instead.
        if (shippingCostResolver == null ||
            owningOrder.ShippingOptionId == Guid.Empty ||
            !subscriptionLine.ProductId.HasValue ||
            string.IsNullOrWhiteSpace(invoice.ShippingAddress?.CountryCode))
        {
            return null;
        }

        ShippingOption? shippingOption;
        Products.Models.Product? product;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var data = await scope.ExecuteWithContextAsync(async db =>
            {
                var opt = await db.ShippingOptions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(so => so.Id == owningOrder.ShippingOptionId && so.IsEnabled, ct);
                var prod = await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                    .FirstOrDefaultAsync(p => p.Id == subscriptionLine.ProductId.Value, ct);
                return (Option: opt, Product: prod);
            });
            scope.Complete();
            shippingOption = data.Option;
            product = data.Product;
        }

        if (shippingOption == null ||
            (!string.IsNullOrWhiteSpace(shippingOption.ProviderKey) &&
             !string.Equals(shippingOption.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var effectivePackages = product?.PackageConfigurations is { Count: > 0 } variantPackages
            ? variantPackages
            : product?.ProductRoot?.DefaultPackageConfigurations;
        var unitWeightKg = effectivePackages?.Sum(p => Math.Max(0m, p.Weight)) ?? 0m;
        decimal? totalWeightKg = unitWeightKg > 0m ? unitWeightKg * Math.Max(1, subscriptionLine.Quantity) : null;

        var singleItemStoreCost = shippingCostResolver.GetTotalShippingCost(
            shippingOption,
            invoice.ShippingAddress.CountryCode!,
            invoice.ShippingAddress.CountyState?.RegionCode,
            weightKg: totalWeightKg,
            postalCode: invoice.ShippingAddress.PostalCode);

        if (singleItemStoreCost is not > 0m)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ||
            string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return RoundCurrency(singleItemStoreCost.Value, invoice.CurrencyCode);
        }

        if (invoice.PricingExchangeRate is > 0m)
        {
            return RoundCurrency(singleItemStoreCost.Value / invoice.PricingExchangeRate.Value, invoice.CurrencyCode);
        }

        return null;
    }

    private static bool IsDigitalLineItem(LineItem lineItem) =>
        lineItem.ExtendedData.TryGetValue("IsDigital", out var rawDigital) &&
        rawDigital.UnwrapJsonElement() is true or "true" or "True";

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
