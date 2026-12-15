using System.Collections.Concurrent;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.ExchangeRates.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

public class SubscriptionService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    SubscriptionFactory subscriptionFactory,
    InvoiceFactory invoiceFactory,
    PaymentFactory paymentFactory,
    IPaymentProviderManager paymentProviderManager,
    ICurrencyService currencyService,
    IExchangeRateCache exchangeRateCache,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<SubscriptionService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    OrderFactory? orderFactory = null,
    ITaxService? taxService = null,
    IInvoiceNumberGenerator? invoiceNumberGenerator = null) : ISubscriptionService
{
    private const int MaxInvoiceNumberRetryAttempts = 5;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InvoiceNumberLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static SemaphoreSlim GetInvoiceNumberLock(string prefix) =>
        InvoiceNumberLocks.GetOrAdd(prefix ?? string.Empty, _ => new SemaphoreSlim(1, 1));

    public async Task<SubscriptionPageDto> QueryAsync(SubscriptionQueryParameters parameters, CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Subscriptions
                .AsNoTracking()
                .Include(s => s.Customer)
                .AsQueryable()
                .ApplyStoreScope(storeContext, s => s.StoreId);

            if (parameters.Status.HasValue)
            {
                query = query.Where(s => s.Status == parameters.Status.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.PaymentProviderAlias))
            {
                var alias = parameters.PaymentProviderAlias.Trim().ToLowerInvariant();
                query = query.Where(s => s.PaymentProviderAlias == alias);
            }

            if (parameters.CustomerId.HasValue && parameters.CustomerId.Value != Guid.Empty)
            {
                query = query.Where(s => s.CustomerId == parameters.CustomerId.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                query = query.Where(s =>
                    s.PlanName.ToLower().Contains(term) ||
                    s.ProviderSubscriptionId.ToLower().Contains(term) ||
                    (s.Customer != null && s.Customer.Email.ToLower().Contains(term)));
            }

            var totalCount = await query.CountAsync(ct);
            var rows = await query
                .OrderByDescending(s => s.DateCreated)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            var items = rows.Select(MapListItem).ToList();
            return new SubscriptionPageDto(items, totalCount, page, pageSize);
        });
        scope.Complete();
        return result;
    }

    public async Task<Subscription?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty) return null;

        using var scope = efCoreScopeProvider.CreateScope();
        var sub = await scope.ExecuteWithContextAsync(async db =>
            await db.Subscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Include(s => s.Customer)
                .Include(s => s.Product)
                .Include(s => s.SubscriptionInvoices!)
                    .ThenInclude(si => si.Invoice)
                .AsSplitQuery()
                .FirstOrDefaultAsync(s => s.Id == id, ct));
        scope.Complete();
        return sub;
    }

    public async Task<SubscriptionDetailDto?> GetDetailByIdAsync(Guid id, CancellationToken ct = default)
    {
        var sub = await GetByIdAsync(id, ct);
        return sub == null ? null : MapDetail(sub);
    }

    public async Task<List<SubscriptionListItemDto>> GetByCustomerAsync(Guid customerId, CancellationToken ct = default)
    {
        if (customerId == Guid.Empty) return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWithContextAsync(async db =>
            await db.Subscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Include(s => s.Customer)
                .Where(s => s.CustomerId == customerId)
                .OrderByDescending(s => s.DateCreated)
                .ToListAsync(ct));
        scope.Complete();
        return rows.Select(MapListItem).ToList();
    }

    public async Task<SubscriptionMetricsDto> GetMetricsAsync(CancellationToken ct = default)
    {
        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? "USD";

        List<Subscription> subs;
        Dictionary<Guid, string> storeCurrencies;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (subs, storeCurrencies) = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Subscriptions.AsNoTracking().AsQueryable().ApplyStoreScope(storeContext, s => s.StoreId);
                var list = await query.ToListAsync(ct);

                var activeStoreIds = list
                    .Where(x => x.Status == SubscriptionStatus.Active && !x.IsPaused && x.StoreId.HasValue)
                    .Select(x => x.StoreId!.Value)
                    .Distinct()
                    .ToList();

                var currencies = new Dictionary<Guid, string>();
                if (activeStoreIds.Count > 0)
                {
                    var storeRows = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(st => activeStoreIds.Contains(st.Id) && st.StoreCurrencyCode != null)
                        .Select(st => new { st.Id, st.StoreCurrencyCode })
                        .ToListAsync(ct);

                    foreach (var row in storeRows)
                    {
                        if (!string.IsNullOrWhiteSpace(row.StoreCurrencyCode))
                        {
                            currencies[row.Id] = row.StoreCurrencyCode.Trim().ToUpperInvariant();
                        }
                    }
                }

                return (list, currencies);
            });
            scope.Complete();
        }

        var activeAmounts = subs
            .Where(x => x.Status == SubscriptionStatus.Active && !x.IsPaused)
            .Select(s =>
            {
                if (s.AmountInStoreCurrency.HasValue)
                {
                    var subscriptionStoreCurrency = s.StoreId.HasValue && storeCurrencies.TryGetValue(s.StoreId.Value, out var sc)
                        ? sc
                        : storeCurrency;
                    return (Subscription: s, UnitAmount: s.AmountInStoreCurrency.Value, SourceCurrency: subscriptionStoreCurrency);
                }

                var presentmentCurrency = string.IsNullOrWhiteSpace(s.CurrencyCode)
                    ? storeCurrency
                    : s.CurrencyCode.Trim().ToUpperInvariant();
                return (Subscription: s, UnitAmount: s.Amount, SourceCurrency: presentmentCurrency);
            })
            .ToList();

        var fx = await ReportingCurrencyConverter.CreateAsync(
            exchangeRateCache,
            currencyService,
            activeAmounts.Select(x => x.SourceCurrency),
            storeCurrency,
            ct);
        var mrr = 0m;
        foreach (var (s, sourceUnitAmount, sourceCurrency) in activeAmounts)
        {
            // A missing rate excludes the subscription from MRR instead of counting it 1:1.
            var rate = fx.GetRate(sourceCurrency);
            if (!rate.HasValue)
            {
                fx.RecordSkipped(sourceCurrency, storeCurrency, sourceUnitAmount * Math.Max(1, s.Quantity));
                continue;
            }

            var unitAmount = rate.Value != 1m ? sourceUnitAmount * rate.Value : sourceUnitAmount;
            var baseAmount = unitAmount * Math.Max(1, s.Quantity);
            var intervalCount = Math.Max(1, s.BillingIntervalCount);
            var monthlyEquivalent = s.BillingInterval switch
            {
                BillingInterval.Daily => (baseAmount * 30m) / intervalCount,
                BillingInterval.Weekly => (baseAmount * 52m / 12m) / intervalCount,
                BillingInterval.Monthly => baseAmount / intervalCount,
                BillingInterval.Yearly => baseAmount / (12m * intervalCount),
                _ => baseAmount / intervalCount
            };
            mrr += monthlyEquivalent;
        }

        fx.LogSkipped(logger, "Subscription metrics");

        return new SubscriptionMetricsDto
        {
            ActiveCount = subs.Count(s => s.Status == SubscriptionStatus.Active),
            TrialingCount = subs.Count(s => s.Status == SubscriptionStatus.Trialing),
            PastDueCount = subs.Count(s => s.Status == SubscriptionStatus.PastDue),
            PausedCount = subs.Count(s => s.Status == SubscriptionStatus.Paused || s.IsPaused),
            CancelledCount = subs.Count(s => s.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended),
            MonthlyRecurringRevenueInStoreCurrency = currencyService.Round(mrr, storeCurrency),
            StoreCurrencyCode = storeCurrency
        };
    }

    public async Task<CrudResult<Subscription>> CreateSubscriptionAsync(CreateSubscriptionParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        if (parameters.CustomerId == Guid.Empty || parameters.ProductId == Guid.Empty)
        {
            result.AddErrorMessage("CustomerId and ProductId are required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.PaymentProviderAlias))
        {
            result.AddErrorMessage("PaymentProviderAlias is required.");
            return result;
        }

        var initialStoreScopeTarget = await ResolveStoreScopeMetadataAsync(parameters.StoreId, ct);
        using var initialStoreScope = storeContext.BeginResolvedStoreScope(initialStoreScopeTarget);

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? "USD";
        var pricesIncludeTax = runtime?.Merchello.PricesIncludeTax ?? false;

        // Load customer & product in a short read scope (never hold scope open across gateway HTTP calls!)
        string customerEmail;
        string? customerName;
        bool customerTaxExempt;
        string productName;
        decimal defaultAmount;
        BillingInterval effectiveInterval;
        int effectiveIntervalCount;
        int? effectiveTrialDays;
        string? configuredProviderPlanId;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var snapshot = await readScope.ExecuteWithContextAsync(async db =>
            {
                var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == parameters.CustomerId, ct);
                var product = await db.Products.AsNoTracking().Include(p => p.ProductRoot).FirstOrDefaultAsync(p => p.Id == parameters.ProductId, ct);
                return (Customer: customer, Product: product);
            });
            readScope.Complete();

            if (snapshot.Customer == null)
            {
                result.AddErrorMessage("Customer not found.");
                return result;
            }

            if (snapshot.Product == null)
            {
                result.AddErrorMessage("Product not found.");
                return result;
            }

            customerEmail = snapshot.Customer.Email;
            customerName = string.Join(" ", new[] { snapshot.Customer.FirstName, snapshot.Customer.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
            customerTaxExempt = snapshot.Customer.TaxExempt;
            productName = parameters.PlanName ?? snapshot.Product.Name ?? snapshot.Product.ProductRoot?.RootName ?? "Subscription";
            defaultAmount = parameters.UnitAmount ?? snapshot.Product.Price;
            effectiveInterval = parameters.BillingInterval ?? snapshot.Product.ProductRoot?.SubscriptionBillingInterval ?? BillingInterval.Monthly;
            effectiveIntervalCount = Math.Max(1, parameters.BillingIntervalCount ?? snapshot.Product.ProductRoot?.SubscriptionBillingIntervalCount ?? 1);
            effectiveTrialDays = parameters.TrialDays ?? snapshot.Product.ProductRoot?.SubscriptionTrialDays;

            configuredProviderPlanId = parameters.ProviderPlanId;
            if (string.IsNullOrWhiteSpace(configuredProviderPlanId) && snapshot.Product.ProductRoot?.ExtendedData != null)
            {
                var providerAliasLower = parameters.PaymentProviderAlias.Trim().ToLowerInvariant();
                var extKey = providerAliasLower switch
                {
                    "stripe" => Constants.ExtendedDataKeys.StripePriceId,
                    "paypal" => Constants.ExtendedDataKeys.PayPalPlanId,
                    "braintree" => Constants.ExtendedDataKeys.BraintreePlanId,
                    _ => null
                };
                if (extKey != null && snapshot.Product.ProductRoot.ExtendedData.TryGetValue(extKey, out var val))
                {
                    configuredProviderPlanId = val.UnwrapJsonElement()?.ToString();
                }
            }
        }

        var currency = string.IsNullOrWhiteSpace(parameters.CurrencyCode)
            ? storeCurrency
            : parameters.CurrencyCode.Trim().ToUpperInvariant();
        var qty = Math.Max(1, parameters.Quantity);

        decimal? amountInStore = string.Equals(currency, storeCurrency, StringComparison.OrdinalIgnoreCase)
            ? defaultAmount
            : null;
        if (!string.Equals(currency, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var rate = await exchangeRateCache.GetRateAsync(currency, storeCurrency, ct);
            if (rate.HasValue && rate.Value > 0m)
            {
                amountInStore = currencyService.Round(defaultAmount * rate.Value, storeCurrency);
            }
        }

        var providerAlias = parameters.PaymentProviderAlias.Trim().ToLowerInvariant();
        var hasTrial = effectiveTrialDays.HasValue && effectiveTrialDays.Value > 0;
        var initialTrialEndsAt = hasTrial ? DateTime.UtcNow.AddDays(effectiveTrialDays!.Value) : (DateTime?)null;
        var initialStatus = hasTrial ? SubscriptionStatus.Trialing : SubscriptionStatus.Active;
        var taxIncludedInRenewal = parameters.TaxIncludedInRenewalAmount ?? (pricesIncludeTax && !customerTaxExempt);

        // Publish cancelable SubscriptionCreatingNotification BEFORE calling the remote payment gateway
        // so a cancelling handler never leaves an orphaned live billing subscription at Stripe/PayPal/Braintree.
        var preFlightSubscription = subscriptionFactory.Create(
            customerId: parameters.CustomerId,
            productId: parameters.ProductId,
            planName: productName,
            paymentProviderAlias: providerAlias,
            providerSubscriptionId: $"pending_{Guid.NewGuid():N}",
            billingInterval: effectiveInterval,
            billingIntervalCount: effectiveIntervalCount,
            amount: defaultAmount,
            currencyCode: currency,
            quantity: qty,
            storeId: parameters.StoreId ?? storeContext?.GetStampStoreId(),
            providerCustomerId: parameters.ProviderCustomerId,
            providerPlanId: configuredProviderPlanId,
            savedPaymentMethodId: parameters.SavedPaymentMethodId,
            amountInStoreCurrency: amountInStore,
            status: initialStatus,
            hasTrial: hasTrial,
            trialEndsAt: initialTrialEndsAt);

        if (taxIncludedInRenewal)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal] = true;
        }

        if (parameters.InitialLineItemId.HasValue && parameters.InitialLineItemId.Value != Guid.Empty)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionInitialLineItemId] =
                parameters.InitialLineItemId.Value.ToString();
        }

        var creatingNotification = new SubscriptionCreatingNotification(preFlightSubscription);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, ct) || creatingNotification.Cancel)
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Subscription creation was cancelled.");
            return result;
        }

        // Preserve any handler modifications applied to the pre-flight subscription entity
        var effectivePlanName = preFlightSubscription.PlanName;
        var effectiveProviderPlanId = preFlightSubscription.ProviderPlanId;
        var effectiveAmount = preFlightSubscription.Amount;
        var effectiveCurrency = string.IsNullOrWhiteSpace(preFlightSubscription.CurrencyCode)
            ? storeCurrency
            : preFlightSubscription.CurrencyCode.Trim().ToUpperInvariant();
        var effectiveQty = Math.Max(1, preFlightSubscription.Quantity);
        var finalInterval = preFlightSubscription.BillingInterval;
        var finalIntervalCount = Math.Max(1, preFlightSubscription.BillingIntervalCount);
        var effectiveProviderCustomerId = preFlightSubscription.ProviderCustomerId;
        var effectiveSavedPaymentMethodId = preFlightSubscription.SavedPaymentMethodId;
        var effectiveStoreId = preFlightSubscription.StoreId;
        var effectiveAmountInStore = preFlightSubscription.AmountInStoreCurrency;

        var amountOrCurrencyChanged = effectiveAmount != defaultAmount ||
            !string.Equals(effectiveCurrency, currency, StringComparison.OrdinalIgnoreCase);
        if (amountOrCurrencyChanged && effectiveAmountInStore == amountInStore)
        {
            if (string.Equals(effectiveCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
            {
                effectiveAmountInStore = effectiveAmount;
            }
            else
            {
                effectiveAmountInStore = null;
                var rate = await exchangeRateCache.GetRateAsync(effectiveCurrency, storeCurrency, ct);
                if (rate.HasValue && rate.Value > 0m)
                {
                    effectiveAmountInStore = currencyService.Round(effectiveAmount * rate.Value, storeCurrency);
                }
            }
        }

        var effectiveHasTrial = preFlightSubscription.HasTrial;
        if (!effectiveHasTrial)
        {
            effectiveTrialDays = null;
        }
        else if (!hasTrial || preFlightSubscription.TrialEndsAt != initialTrialEndsAt)
        {
            if (preFlightSubscription.TrialEndsAt.HasValue)
            {
                var remainingDays = (int)Math.Ceiling((preFlightSubscription.TrialEndsAt.Value - DateTime.UtcNow).TotalDays);
                effectiveTrialDays = remainingDays > 0 ? remainingDays : null;
            }
            else
            {
                effectiveTrialDays = null;
            }
        }

        // Delegate to companion ISubscriptionPaymentProvider if available on the selected payment provider
        var effectiveStoreScopeTarget = effectiveStoreId.HasValue && effectiveStoreId != parameters.StoreId
            ? await ResolveStoreScopeMetadataAsync(effectiveStoreId, ct)
            : null;
        using var effectiveStoreScope = storeContext.BeginResolvedStoreScope(effectiveStoreScopeTarget);

        var registered = await paymentProviderManager.GetProviderAsync(providerAlias, requireEnabled: false, ct);
        ProviderSubscriptionResult? providerResult = null;
        if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
        {
            providerResult = await subProvider.CreateSubscriptionAsync(new CreateProviderSubscriptionRequest
            {
                CustomerId = parameters.CustomerId,
                CustomerEmail = customerEmail,
                CustomerName = customerName,
                ProviderCustomerId = effectiveProviderCustomerId,
                ProviderPaymentMethodId = parameters.ProviderPaymentMethodId,
                ProductId = parameters.ProductId,
                PlanName = effectivePlanName,
                ProviderPlanId = effectiveProviderPlanId,
                UnitAmount = effectiveAmount,
                CurrencyCode = effectiveCurrency,
                Quantity = effectiveQty,
                BillingInterval = finalInterval,
                BillingIntervalCount = finalIntervalCount,
                TrialDays = effectiveTrialDays,
                FirstBillingDateUtc = parameters.FirstBillingDateUtc,
                ReturnUrl = parameters.ReturnUrl,
                CancelUrl = parameters.CancelUrl
            }, ct);

            if (!providerResult.Success)
            {
                result.AddErrorMessage(providerResult.ErrorMessage ?? $"Provider '{providerAlias}' failed to create subscription.");
                return result;
            }
        }

        // When Period 1 was already collected at checkout (FirstBillingDateUtc deferred) without a real trial,
        // keep status Active (not Trialing) and avoid reporting a fake trial end date.
        var deferredPaidInitialCycle = !effectiveHasTrial && parameters.FirstBillingDateUtc.HasValue;
        var trialEndsAt = !effectiveHasTrial || deferredPaidInitialCycle
            ? null
            : (providerResult?.TrialEndsAtUtc ?? preFlightSubscription.TrialEndsAt);

        var fallbackStatus = preFlightSubscription.Status;
        if (fallbackStatus == initialStatus)
        {
            fallbackStatus = effectiveHasTrial && !deferredPaidInitialCycle
                ? SubscriptionStatus.Trialing
                : SubscriptionStatus.Active;
        }

        var status = deferredPaidInitialCycle && providerResult?.Status == SubscriptionStatus.Trialing
            ? SubscriptionStatus.Active
            : (providerResult?.Status ?? fallbackStatus);

        var subscription = subscriptionFactory.Create(
            customerId: parameters.CustomerId,
            productId: parameters.ProductId,
            planName: effectivePlanName,
            paymentProviderAlias: providerAlias,
            providerSubscriptionId: providerResult?.ProviderSubscriptionId ?? $"sub_{Guid.NewGuid():N}",
            billingInterval: finalInterval,
            billingIntervalCount: finalIntervalCount,
            amount: effectiveAmount,
            currencyCode: effectiveCurrency,
            quantity: effectiveQty,
            storeId: effectiveStoreId,
            providerCustomerId: providerResult?.ProviderCustomerId ?? effectiveProviderCustomerId,
            providerPlanId: providerResult?.ProviderPlanId ?? effectiveProviderPlanId,
            savedPaymentMethodId: effectiveSavedPaymentMethodId,
            amountInStoreCurrency: effectiveAmountInStore,
            status: status,
            hasTrial: effectiveHasTrial,
            trialEndsAt: trialEndsAt,
            currentPeriodStart: providerResult?.CurrentPeriodStartUtc ?? DateTime.UtcNow,
            currentPeriodEnd: deferredPaidInitialCycle
                ? parameters.FirstBillingDateUtc
                : providerResult?.CurrentPeriodEndUtc,
            nextBillingDate: deferredPaidInitialCycle
                ? parameters.FirstBillingDateUtc
                : providerResult?.NextBillingDateUtc);

        foreach (var (key, value) in preFlightSubscription.ExtendedData)
        {
            subscription.ExtendedData[key] = value;
        }

        if (!string.IsNullOrWhiteSpace(providerResult?.ApprovalRedirectUrl))
        {
            subscription.ExtendedData["ApprovalRedirectUrl"] = providerResult.ApprovalRedirectUrl;
        }

        // Once a remote provider has created a live subscription, do not allow request-abort cancellation
        // to abort local persistence and orphan the gateway subscription.
        var persistCt = providerResult != null ? CancellationToken.None : ct;

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                db.Subscriptions.Add(subscription);
                if (parameters.InitialInvoiceId.HasValue && parameters.InitialInvoiceId.Value != Guid.Empty)
                {
                    db.SubscriptionInvoices.Add(subscriptionFactory.CreateSubscriptionInvoice(
                        subscription.Id,
                        parameters.InitialInvoiceId.Value,
                        subscription.CurrentPeriodStart ?? DateTime.UtcNow,
                        subscription.CurrentPeriodEnd ?? DateTime.UtcNow));
                }

                await db.SaveChangesAsync(persistCt);
                return true;
            });
            writeScope.Complete();
        }

        await notificationPublisher.PublishAsync(new SubscriptionCreatedNotification(subscription), persistCt);
        result.ResultObject = subscription;
        return result;
    }

    public async Task<CrudResult<Subscription>> CancelAsync(
        Guid subscriptionId,
        bool cancelAtPeriodEnd = true,
        string? reason = null,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var existing = await GetByIdAsync(subscriptionId, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        if (existing.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended)
        {
            result.AddErrorMessage($"Subscription is already {existing.Status}.");
            return result;
        }

        var cancelling = new SubscriptionCancellingNotification(existing, cancelAtPeriodEnd, reason);
        if (await notificationPublisher.PublishCancelableAsync(cancelling, ct) || cancelling.Cancel)
        {
            result.AddErrorMessage(cancelling.CancelReason ?? "Subscription cancellation was blocked.");
            return result;
        }

        // Notify provider outside DB scope inside the subscription's owning store scope;
        // if provider only supports immediate cancel, reflect that locally.
        var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var effectiveCancelAtPeriodEnd = cancelAtPeriodEnd;
        var gatewayMutated = false;
        var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
        if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
        {
            if (cancelAtPeriodEnd && !subProvider.SubscriptionCapabilities.SupportsCancelAtPeriodEnd)
            {
                effectiveCancelAtPeriodEnd = false;
            }

            var providerRes = await subProvider.CancelSubscriptionAsync(existing.ProviderSubscriptionId, effectiveCancelAtPeriodEnd, reason, ct);
            if (!providerRes.Success)
            {
                result.AddErrorMessage(providerRes.ErrorMessage ?? "Payment provider failed to cancel subscription.");
                return result;
            }

            gatewayMutated = true;
        }

        // Once the external gateway has been mutated, never let request-abort cancellation leave DB out of sync.
        var persistCt = gatewayMutated ? CancellationToken.None : ct;

        Subscription? updated = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                if (sub == null) return null;

                var now = DateTime.UtcNow;
                sub.CancelAtPeriodEnd = effectiveCancelAtPeriodEnd;
                sub.CancelledAt = now;
                sub.CancellationReason = string.IsNullOrWhiteSpace(reason) ? sub.CancellationReason : reason.Trim();
                if (!effectiveCancelAtPeriodEnd)
                {
                    sub.Status = SubscriptionStatus.Cancelled;
                    sub.EndedAt = now;
                    sub.NextBillingDate = null;
                }
                sub.DateUpdated = now;
                await db.SaveChangesAsync(persistCt);
                return sub;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        await notificationPublisher.PublishAsync(new SubscriptionCancelledNotification(updated, effectiveCancelAtPeriodEnd, reason), persistCt);
        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Subscription>> PauseAsync(Guid subscriptionId, DateTime? resumeAtUtc = null, CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var existing = await GetByIdAsync(subscriptionId, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        if (existing.Status is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing))
        {
            result.AddErrorMessage($"Cannot pause a subscription in {existing.Status} status.");
            return result;
        }

        var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var gatewayMutated = false;
        var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
        if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
        {
            if (!subProvider.SubscriptionCapabilities.SupportsPause)
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support pausing subscriptions.");
                return result;
            }

            var providerRes = await subProvider.PauseSubscriptionAsync(existing.ProviderSubscriptionId, resumeAtUtc, ct);
            if (!providerRes.Success)
            {
                result.AddErrorMessage(providerRes.ErrorMessage ?? "Payment provider failed to pause subscription.");
                return result;
            }

            gatewayMutated = true;
        }

        var persistCt = gatewayMutated ? CancellationToken.None : ct;

        Subscription? updated = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                if (sub == null) return null;

                var now = DateTime.UtcNow;
                sub.IsPaused = true;
                sub.Status = SubscriptionStatus.Paused;
                sub.PausedAt = now;
                sub.ResumeAt = resumeAtUtc;
                sub.DateUpdated = now;
                await db.SaveChangesAsync(persistCt);
                return sub;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        await notificationPublisher.PublishAsync(new SubscriptionPausedNotification(updated, resumeAtUtc), persistCt);
        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Subscription>> ResumeAsync(Guid subscriptionId, CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var existing = await GetByIdAsync(subscriptionId, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        var canResume = existing.Status == SubscriptionStatus.Paused ||
                        (existing.Status == SubscriptionStatus.Active && existing.CancelAtPeriodEnd);
        if (!canResume)
        {
            result.AddErrorMessage($"Cannot resume a subscription in {existing.Status} status.");
            return result;
        }

        var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var gatewayMutated = false;
        var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
        if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
        {
            if (!subProvider.SubscriptionCapabilities.SupportsPause)
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support resuming subscriptions.");
                return result;
            }

            var providerRes = await subProvider.ResumeSubscriptionAsync(existing.ProviderSubscriptionId, ct);
            if (!providerRes.Success)
            {
                result.AddErrorMessage(providerRes.ErrorMessage ?? "Payment provider failed to resume subscription.");
                return result;
            }

            gatewayMutated = true;
        }

        var persistCt = gatewayMutated ? CancellationToken.None : ct;

        Subscription? updated = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                if (sub == null) return null;

                var now = DateTime.UtcNow;
                sub.IsPaused = false;
                sub.Status = SubscriptionStatus.Active;
                sub.PausedAt = null;
                sub.ResumeAt = null;
                sub.CancelAtPeriodEnd = false;
                sub.DateUpdated = now;
                await db.SaveChangesAsync(persistCt);
                return sub;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        await notificationPublisher.PublishAsync(new SubscriptionResumedNotification(updated), persistCt);
        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Subscription>> UpdateQuantityAsync(Guid subscriptionId, int quantity, CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        if (quantity < 1)
        {
            result.AddErrorMessage("Quantity must be at least 1.");
            return result;
        }

        var existing = await GetByIdAsync(subscriptionId, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        if (existing.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended)
        {
            result.AddErrorMessage($"Cannot update quantity on a subscription in {existing.Status} status.");
            return result;
        }

        var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var gatewayMutated = false;
        var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
        if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
        {
            if (!subProvider.SubscriptionCapabilities.SupportsQuantityChange)
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support updating subscription quantity.");
                return result;
            }

            var providerRes = await subProvider.UpdateSubscriptionQuantityAsync(
                existing.ProviderSubscriptionId,
                quantity,
                existing.Amount,
                ct);
            if (!providerRes.Success)
            {
                result.AddErrorMessage(providerRes.ErrorMessage ?? "Payment provider failed to update quantity.");
                return result;
            }

            gatewayMutated = true;
        }

        var persistCt = gatewayMutated ? CancellationToken.None : ct;

        Subscription? updated = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                if (sub == null) return null;

                sub.Quantity = quantity;
                sub.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(persistCt);
                return sub;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<string>> CreateCustomerPortalUrlAsync(Guid subscriptionId, string returnUrl, CancellationToken ct = default)
    {
        var result = new CrudResult<string>();
        var existing = await GetByIdAsync(subscriptionId, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(existing.ProviderCustomerId))
        {
            result.AddErrorMessage("Subscription does not have a provider customer identifier for billing portal access.");
            return result;
        }

        var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
        if (registered?.Provider is not ISubscriptionPaymentProvider subProvider || !subProvider.SubscriptionCapabilities.SupportsCustomerPortal)
        {
            result.AddErrorMessage($"Provider '{existing.PaymentProviderAlias}' does not support a hosted billing portal.");
            return result;
        }

        var portalRes = await subProvider.CreateCustomerPortalSessionAsync(existing.ProviderCustomerId, returnUrl, ct);
        if (!portalRes.Success || string.IsNullOrWhiteSpace(portalRes.Url))
        {
            result.AddErrorMessage(portalRes.ErrorMessage ?? "Unable to create billing portal session.");
            return result;
        }

        result.ResultObject = portalRes.Url;
        return result;
    }

    public async Task<CrudResult<Subscription>> ProcessRenewalWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        string? transactionId = null,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var alias = paymentProviderAlias.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(data.ProviderSubscriptionId))
        {
            result.AddErrorMessage("ProviderSubscriptionId is required for renewal webhook.");
            return result;
        }

        // Pre-resolve subscription metadata (store-scoped), original customer address, product, and tax rate outside write scope
        Guid? preloadedStoreId = null;
        string? preloadedStoreKey = null;
        bool preloadedIsDefaultStore = false;
        bool preloadedIsMultiStoreActive = false;
        Guid? preloadedTaxGroupId = null;
        string? preloadedSku = null;
        decimal preloadedCost = 0m;
        decimal preloadedTaxRate = 0m;
        bool preloadedTaxExempt = false;
        string? subCurrencyCheck = null;
        Address? preloadedBillingAddress = null;
        Address? preloadedShippingAddress = null;
        string? preloadedCustomerName = null;
        Guid preloadedWarehouseId = Guid.Empty;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var meta = await readScope.ExecuteWithContextAsync(async db =>
            {
                var subRow = await db.Subscriptions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Include(s => s.Customer)
                    .Include(s => s.Product)
                        .ThenInclude(p => p!.ProductRoot)
                    .FirstOrDefaultAsync(
                        s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                        ct);
                if (subRow == null) return null;

                Guid? resolvedStoreId = subRow.StoreId;
                string? storeKey = null;
                var isDefaultStore = false;
                if (subRow.StoreId.HasValue)
                {
                    var storeMeta = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.Id == subRow.StoreId.Value)
                        .Select(s => new { s.StoreKey, s.IsDefault })
                        .FirstOrDefaultAsync(ct);
                    storeKey = storeMeta?.StoreKey;
                    isDefaultStore = storeMeta?.IsDefault ?? false;
                }
                else
                {
                    var defaultStoreMeta = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                        .FirstOrDefaultAsync(ct);
                    if (defaultStoreMeta != null)
                    {
                        resolvedStoreId = defaultStoreMeta.Id;
                        storeKey = defaultStoreMeta.StoreKey;
                    }

                    isDefaultStore = true;
                }

                var isMultiStoreActive = await db.MerchelloStores
                    .AsNoTracking()
                    .CountAsync(s => s.IsActive, ct) > 1;

                // Prefer billing/shipping addresses from the subscription's initial/latest invoice
                var priorInvoice = await (
                    from si in db.SubscriptionInvoices.AsNoTracking()
                    join i in db.Invoices.AsNoTracking() on si.InvoiceId equals i.Id
                    where si.SubscriptionId == subRow.Id
                    orderby si.DateCreated descending
                    select new { i.BillingAddress, i.ShippingAddress })
                    .FirstOrDefaultAsync(ct);

                var whId = Guid.Empty;
                if (subRow.StoreId.HasValue)
                {
                    whId = await db.MerchelloStoreWarehouses
                        .AsNoTracking()
                        .Where(sw => sw.StoreId == subRow.StoreId.Value)
                        .OrderBy(sw => sw.SortOrder)
                        .Select(sw => sw.WarehouseId)
                        .FirstOrDefaultAsync(ct);
                }

                if (whId == Guid.Empty)
                {
                    whId = await db.Warehouses.AsNoTracking().Select(w => w.Id).FirstOrDefaultAsync(ct);
                }

                var custName = string.Join(" ", new[] { subRow.Customer?.FirstName, subRow.Customer?.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
                return new
                {
                    StoreId = resolvedStoreId,
                    StoreKey = storeKey,
                    IsDefaultStore = isDefaultStore,
                    IsMultiStoreActive = isMultiStoreActive,
                    subRow.CurrencyCode,
                    TaxExempt = subRow.Customer?.TaxExempt ?? false,
                    TaxGroupId = subRow.Product?.ProductRoot?.TaxGroupId,
                    Sku = subRow.Product?.Sku,
                    Cost = subRow.Product?.CostOfGoods ?? 0m,
                    WarehouseId = whId,
                    BillingAddress = priorInvoice?.BillingAddress,
                    ShippingAddress = priorInvoice?.ShippingAddress,
                    CustomerName = string.IsNullOrWhiteSpace(custName) ? null : custName
                };
            });
            readScope.Complete();

            if (meta == null)
            {
                logger.LogWarning("Renewal webhook received for unknown or out-of-scope subscription {Provider}:{SubId}", alias, data.ProviderSubscriptionId);
                result.AddErrorMessage("Subscription not found for renewal webhook.");
                return result;
            }

            preloadedStoreId = meta.StoreId;
            preloadedStoreKey = meta.StoreKey;
            preloadedIsDefaultStore = meta.IsDefaultStore;
            preloadedIsMultiStoreActive = meta.IsMultiStoreActive;
            subCurrencyCheck = meta.CurrencyCode;
            preloadedTaxExempt = meta.TaxExempt;
            preloadedTaxGroupId = meta.TaxGroupId;
            preloadedSku = meta.Sku;
            preloadedCost = meta.Cost;
            preloadedWarehouseId = meta.WarehouseId;
            preloadedBillingAddress = meta.BillingAddress;
            preloadedShippingAddress = meta.ShippingAddress;
            preloadedCustomerName = meta.CustomerName;
        }

        // Enter the subscription's owning store scope so runtime settings, currency, tax, and invoice numbering match the right store
        using var subStoreScope = storeContext != null && (preloadedStoreId.HasValue || preloadedIsDefaultStore)
            ? storeContext.BeginScope(
                preloadedStoreId ?? Guid.Empty,
                preloadedStoreKey,
                isDefaultStore: preloadedIsDefaultStore,
                isMultiStoreActive: preloadedIsMultiStoreActive)
            : null;

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? "USD";
        var prefix = runtime?.Merchello.InvoiceNumberPrefix ?? "INV-";
        var template = runtime?.Merchello.InvoiceNumberTemplate;
        var defaultCountry = runtime?.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode;
        var pricesIncludeTax = runtime?.Merchello.PricesIncludeTax ?? false;

        // Pre-fetch FX quote outside DB scope if webhook currency differs from store currency
        var fxCurrencyCandidate = !string.IsNullOrWhiteSpace(data.CurrencyCode) ? data.CurrencyCode.Trim().ToUpperInvariant() : null;
        var effectiveCurrencyForFx = fxCurrencyCandidate ?? subCurrencyCheck ?? storeCurrency;
        ExchangeRates.Models.ExchangeRateQuote? preloadedQuote = null;
        if (!string.IsNullOrWhiteSpace(effectiveCurrencyForFx) &&
            !string.Equals(effectiveCurrencyForFx, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            preloadedQuote = await exchangeRateCache.GetRateQuoteAsync(effectiveCurrencyForFx, storeCurrency, ct);
        }

        var taxCountry = !string.IsNullOrWhiteSpace(preloadedShippingAddress?.CountryCode)
            ? preloadedShippingAddress!.CountryCode!
            : (!string.IsNullOrWhiteSpace(preloadedBillingAddress?.CountryCode) ? preloadedBillingAddress!.CountryCode! : defaultCountry);
        var taxRegion = !string.IsNullOrWhiteSpace(preloadedShippingAddress?.CountyState?.RegionCode)
            ? preloadedShippingAddress!.CountyState!.RegionCode
            : preloadedBillingAddress?.CountyState?.RegionCode;

        if (!preloadedTaxExempt && preloadedTaxGroupId.HasValue && preloadedTaxGroupId.Value != Guid.Empty && taxService != null)
        {
            preloadedTaxRate = await taxService.GetApplicableRateAsync(preloadedTaxGroupId.Value, taxCountry, taxRegion, ct);
        }

        Subscription? renewedSub = null;
        Invoice? renewalInvoice = null;
        var duplicate = false;

        var invoiceNumberLock = GetInvoiceNumberLock(prefix);
        await invoiceNumberLock.WaitAsync(ct);
        try
        {
            for (var attempt = 0; attempt < MaxInvoiceNumberRetryAttempts; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        var outcome = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var sub = await db.Subscriptions
                                .ApplyStoreScope(storeContext, s => s.StoreId)
                                .Include(s => s.Customer)
                                .FirstOrDefaultAsync(
                                    s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                                    ct);
                            if (sub == null)
                            {
                                return (Sub: (Subscription?)null, Inv: (Invoice?)null, IsDuplicate: false);
                            }

                            // Idempotency guard: skip duplicate provider renewal invoice IDs
                            if (!string.IsNullOrWhiteSpace(data.ProviderInvoiceId))
                            {
                                var alreadyExists = await db.SubscriptionInvoices.AnyAsync(
                                    si => si.SubscriptionId == sub.Id && si.ProviderInvoiceId == data.ProviderInvoiceId,
                                    ct);
                                if (alreadyExists)
                                {
                                    return (Sub: sub, Inv: (Invoice?)null, IsDuplicate: true);
                                }
                            }

                            var now = DateTime.UtcNow;
                            var periodStart = data.CurrentPeriodStartUtc ?? sub.CurrentPeriodEnd ?? now;
                            var periodEnd = data.CurrentPeriodEndUtc ?? SubscriptionFactory.ComputeNextPeriodDate(periodStart, sub.BillingInterval, sub.BillingIntervalCount);
                            var currency = string.IsNullOrWhiteSpace(data.CurrencyCode) ? sub.CurrencyCode : data.CurrencyCode.Trim().ToUpperInvariant();
                            var effectiveQty = Math.Max(1, data.Quantity ?? sub.Quantity);
                            var renewalTotal = currencyService.Round(data.Amount ?? (sub.Amount * effectiveQty), currency);

                            // Split net/tax when either the store uses gross pricing OR the subscription was provisioned
                            // with tax included in its recurring amount (marked in ExtendedData). Legacy pre-fix net
                            // subscriptions without the marker collected net only, so we do not retroactively strip tax.
                            var taxIncludedInRenewal = pricesIncludeTax || HasSubscriptionTaxIncludedInRenewal(sub);
                            var applyTaxOnRenewal = taxIncludedInRenewal && !preloadedTaxExempt && preloadedTaxRate > 0m && renewalTotal > 0m;
                            decimal renewalTax = 0m;
                            decimal renewalSubTotal = renewalTotal;
                            if (applyTaxOnRenewal)
                            {
                                var net = currencyService.Round(renewalTotal / (1m + (preloadedTaxRate / 100m)), currency);
                                renewalTax = Math.Max(0m, currencyService.Round(renewalTotal - net, currency));
                                renewalSubTotal = pricesIncludeTax ? renewalTotal : net;
                            }

                            var numGen = invoiceNumberGenerator ?? new SequentialInvoiceNumberGenerator();
                            var invoiceNumber = await numGen.GenerateNextAsync(db, new InvoiceNumberGenerationContext
                            {
                                Prefix = prefix,
                                Template = template,
                                StoreKey = preloadedStoreKey ?? storeContext?.CurrentStoreKey ?? Constants.MultiStore.DefaultStoreKey,
                                UtcNow = now
                            }, ct);

                            var customerEmail = sub.Customer?.Email ?? string.Empty;
                            var customerName = preloadedCustomerName ?? customerEmail;
                            Address CloneOrDefault(Address? source) => source != null
                                ? new Address
                                {
                                    Name = string.IsNullOrWhiteSpace(source.Name) ? customerName : source.Name,
                                    Company = source.Company,
                                    AddressOne = source.AddressOne,
                                    AddressTwo = source.AddressTwo,
                                    TownCity = source.TownCity,
                                    CountyState = source.CountyState != null
                                        ? new CountyState { Name = source.CountyState.Name, RegionCode = source.CountyState.RegionCode }
                                        : new CountyState(),
                                    Country = source.Country,
                                    CountryCode = string.IsNullOrWhiteSpace(source.CountryCode) ? defaultCountry : source.CountryCode,
                                    PostalCode = source.PostalCode,
                                    Email = string.IsNullOrWhiteSpace(source.Email) ? customerEmail : source.Email,
                                    Phone = source.Phone
                                }
                                : new Address { Email = customerEmail, Name = customerName, CountryCode = defaultCountry };

                            var inv = invoiceFactory.CreateManual(
                                invoiceNumber: invoiceNumber,
                                customerId: sub.CustomerId,
                                billingAddress: CloneOrDefault(preloadedBillingAddress),
                                shippingAddress: CloneOrDefault(preloadedShippingAddress ?? preloadedBillingAddress),
                                currencyCode: currency,
                                subTotal: renewalSubTotal,
                                tax: renewalTax,
                                total: renewalTotal,
                                authorName: $"Subscription Renewal ({alias})");
                            inv.StoreId = sub.StoreId;
                            inv.StoreCurrencyCode = storeCurrency;
                            inv.PricesIncludeTax = pricesIncludeTax;
                            if (preloadedTaxExempt)
                            {
                                inv.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
                            }

                            decimal? lockedRate = null;
                            if (string.Equals(currency, storeCurrency, StringComparison.OrdinalIgnoreCase))
                            {
                                inv.SubTotalInStoreCurrency = renewalSubTotal;
                                inv.TaxInStoreCurrency = renewalTax;
                                inv.TotalInStoreCurrency = renewalTotal;
                            }
                            else if (preloadedQuote != null && preloadedQuote.Rate > 0m)
                            {
                                lockedRate = preloadedQuote.Rate;
                                inv.PricingExchangeRate = preloadedQuote.Rate;
                                inv.PricingExchangeRateSource = preloadedQuote.Source;
                                inv.PricingExchangeRateTimestampUtc = preloadedQuote.TimestampUtc;
                                inv.SubTotalInStoreCurrency = currencyService.Round(renewalSubTotal * preloadedQuote.Rate, storeCurrency);
                                inv.TaxInStoreCurrency = currencyService.Round(renewalTax * preloadedQuote.Rate, storeCurrency);
                                inv.TotalInStoreCurrency = currencyService.Round(renewalTotal * preloadedQuote.Rate, storeCurrency);
                            }

                            inv.Source = new InvoiceSource
                            {
                                Type = Constants.InvoiceSources.Api,
                                DisplayName = "Subscription Renewal",
                                SourceId = sub.Id.ToString(),
                                SourceName = sub.PlanName,
                                RecordedAtUtc = now
                            };

                            // Attach an Order + LineItem so the renewal invoice appears in customer order history & accounting ledgers
                            var fallbackWarehouseId = preloadedWarehouseId != Guid.Empty
                                ? preloadedWarehouseId
                                : await db.Warehouses.AsNoTracking().Select(w => w.Id).FirstOrDefaultAsync(ct);
                            if (orderFactory != null && fallbackWarehouseId != Guid.Empty)
                            {
                                var renewalOrder = orderFactory.Create(inv.Id, fallbackWarehouseId, Guid.Empty, 0m);
                                renewalOrder.StoreId = inv.StoreId;
                                renewalOrder.Status = OrderStatus.Completed;
                                renewalOrder.CompletedDate = now;
                                renewalOrder.ShippingProviderKey = "subscription";
                                renewalOrder.ShippingServiceCode = "subscription-renewal";
                                renewalOrder.ShippingServiceName = "Subscription Renewal";

                                var unitAmt = currencyService.Round(renewalSubTotal / effectiveQty, currency);
                                var renewalLine = LineItemFactory.CreateCustomLineItem(
                                    renewalOrder.Id,
                                    sub.PlanName,
                                    preloadedSku ?? $"SUB-{sub.Id.ToString("N")[..8].ToUpperInvariant()}",
                                    unitAmt,
                                    preloadedCost,
                                    effectiveQty,
                                    isTaxable: applyTaxOnRenewal,
                                    taxRate: applyTaxOnRenewal ? preloadedTaxRate : 0m);
                                renewalLine.ProductId = sub.ProductId;
                                renewalLine.TaxGroupId = preloadedTaxGroupId;
                                renewalLine.AmountInStoreCurrency = lockedRate.HasValue
                                    ? currencyService.Round(unitAmt * lockedRate.Value, storeCurrency)
                                    : (string.Equals(currency, storeCurrency, StringComparison.OrdinalIgnoreCase) ? unitAmt : null);
                                renewalLine.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
                                renewalOrder.LineItems = [renewalLine];
                                inv.Orders = [renewalOrder];
                            }

                            var payment = paymentFactory.CreatePayment(
                                invoiceId: inv.Id,
                                amount: renewalTotal,
                                currencyCode: currency,
                                storeCurrencyCode: storeCurrency,
                                pricingExchangeRate: lockedRate,
                                providerAlias: alias,
                                transactionId: transactionId ?? data.ProviderInvoiceId ?? $"subinv_{Guid.NewGuid():N}",
                                description: $"Subscription renewal: {sub.PlanName}");
                            payment.WebhookEventId = !string.IsNullOrWhiteSpace(data.ProviderInvoiceId)
                                ? $"{alias}:subinv:{data.ProviderInvoiceId}"
                                : transactionId;
                            inv.Payments ??= [];
                            inv.Payments.Add(payment);

                            db.Invoices.Add(inv);

                            var subInv = subscriptionFactory.CreateSubscriptionInvoice(
                                sub.Id,
                                inv.Id,
                                periodStart,
                                periodEnd,
                                data.ProviderInvoiceId);
                            db.SubscriptionInvoices.Add(subInv);

                            if (sub.Status is not (SubscriptionStatus.Cancelled or SubscriptionStatus.Ended))
                            {
                                sub.Status = SubscriptionStatus.Active;
                                sub.IsPaused = false;
                                sub.NextBillingDate = data.NextBillingDateUtc ?? periodEnd;
                            }
                            sub.CurrentPeriodStart = periodStart;
                            sub.CurrentPeriodEnd = periodEnd;
                            if (data.Quantity.HasValue && data.Quantity.Value > 0)
                            {
                                sub.Quantity = data.Quantity.Value;
                            }
                            sub.DateUpdated = now;

                            await db.SaveChangesAsync(ct);
                            return (Sub: sub, Inv: inv, IsDuplicate: false);
                        });

                        renewedSub = outcome.Sub;
                        renewalInvoice = outcome.Inv;
                        duplicate = outcome.IsDuplicate;
                        scope.Complete();
                    }

                    break;
                }
                catch (DbUpdateException ex) when (IsInvoiceNumberUniqueViolation(ex))
                {
                    logger.LogWarning(
                        ex,
                        "InvoiceNumber unique constraint collision during subscription renewal for {Provider}:{SubId} (attempt {Attempt}/{MaxAttempts}). Retrying on a fresh scope.",
                        alias,
                        data.ProviderSubscriptionId,
                        attempt + 1,
                        MaxInvoiceNumberRetryAttempts);

                    if (attempt == MaxInvoiceNumberRetryAttempts - 1)
                    {
                        throw;
                    }
                }
                catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
                {
                    var confirmedDuplicateSub = await TryLoadDuplicateRenewalSubscriptionAsync(
                        alias,
                        data.ProviderSubscriptionId,
                        data.ProviderInvoiceId,
                        transactionId,
                        ct);

                    if (confirmedDuplicateSub != null)
                    {
                        // Concurrent duplicate renewal webhook verified in DB — treat idempotently
                        logger.LogInformation(
                            "Duplicate concurrent renewal webhook for {Provider}:{SubId} invoice {ProviderInvoiceId} handled idempotently.",
                            alias,
                            data.ProviderSubscriptionId,
                            data.ProviderInvoiceId);
                        renewedSub = confirmedDuplicateSub;
                        duplicate = true;
                        break;
                    }

                    throw;
                }
            }
        }
        finally
        {
            invoiceNumberLock.Release();
        }

        if (renewedSub == null)
        {
            logger.LogWarning("Renewal webhook received for unknown subscription {Provider}:{SubId}", alias, data.ProviderSubscriptionId);
            result.AddErrorMessage("Subscription not found for renewal webhook.");
            return result;
        }

        if (!duplicate)
        {
            await notificationPublisher.PublishAsync(new SubscriptionRenewedNotification(renewedSub, renewalInvoice), CancellationToken.None);
        }

        result.ResultObject = renewedSub;
        return result;
    }

    public async Task<CrudResult<Subscription>> ProcessPaymentFailedWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        string? reason = null,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var alias = paymentProviderAlias.Trim().ToLowerInvariant();
        Subscription? updated = null;
        var ignoredTerminal = false;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(
                        s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                        ct);
                if (sub == null) return null;

                // Never regress a terminal Cancelled/Ended subscription back to PastDue/Unpaid on an out-of-order webhook
                if (sub.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended)
                {
                    ignoredTerminal = true;
                    logger.LogWarning(
                        "Ignoring out-of-order payment-failed webhook for terminal subscription {SubscriptionId} ({Provider}:{SubId}) in {Status} status.",
                        sub.Id,
                        alias,
                        data.ProviderSubscriptionId,
                        sub.Status);
                    return sub;
                }

                sub.Status = data.Status == SubscriptionStatus.Unpaid
                    ? SubscriptionStatus.Unpaid
                    : SubscriptionStatus.PastDue;
                sub.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return sub;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        if (!ignoredTerminal)
        {
            await notificationPublisher.PublishAsync(new SubscriptionPaymentFailedNotification(updated, reason), ct);
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Subscription>> ProcessStatusWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        SubscriptionStatus targetStatus,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var alias = paymentProviderAlias.Trim().ToLowerInvariant();
        Subscription? updated = null;

        SubscriptionStatus? previousStatus = null;
        var previousCancelAtPeriodEnd = false;
        var ignoredTerminal = false;
        var effectiveTargetStatus = data.Status ?? targetStatus;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(
                        s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                        ct);
                if (sub == null) return null;

                previousStatus = sub.Status;
                previousCancelAtPeriodEnd = sub.CancelAtPeriodEnd;

                // Block out-of-order webhook regressions from terminal Cancelled/Ended states
                // (only allow Cancelled -> Ended as the natural period-end completion).
                var isTerminalRegression =
                    (sub.Status == SubscriptionStatus.Ended && effectiveTargetStatus != SubscriptionStatus.Ended) ||
                    (sub.Status == SubscriptionStatus.Cancelled && effectiveTargetStatus is not (SubscriptionStatus.Cancelled or SubscriptionStatus.Ended));
                if (isTerminalRegression)
                {
                    ignoredTerminal = true;
                    logger.LogWarning(
                        "Ignoring out-of-order status webhook ({TargetStatus}) for terminal subscription {SubscriptionId} ({Provider}:{SubId}) in {CurrentStatus} status.",
                        effectiveTargetStatus,
                        sub.Id,
                        alias,
                        data.ProviderSubscriptionId,
                        sub.Status);
                    return sub;
                }

                var now = DateTime.UtcNow;
                sub.Status = effectiveTargetStatus;
                sub.IsPaused = effectiveTargetStatus == SubscriptionStatus.Paused;
                if (data.CancelAtPeriodEnd.HasValue) sub.CancelAtPeriodEnd = data.CancelAtPeriodEnd.Value;
                if (data.CurrentPeriodStartUtc.HasValue) sub.CurrentPeriodStart = data.CurrentPeriodStartUtc;
                if (data.CurrentPeriodEndUtc.HasValue) sub.CurrentPeriodEnd = data.CurrentPeriodEndUtc;
                if (data.NextBillingDateUtc.HasValue) sub.NextBillingDate = data.NextBillingDateUtc;
                if (data.TrialEndsAtUtc.HasValue) sub.TrialEndsAt = data.TrialEndsAtUtc;
                if (data.Quantity.HasValue && data.Quantity.Value > 0) sub.Quantity = data.Quantity.Value;
                if (!string.IsNullOrWhiteSpace(data.ProviderPlanId)) sub.ProviderPlanId = data.ProviderPlanId;
                if (effectiveTargetStatus == SubscriptionStatus.Cancelled)
                {
                    sub.CancelledAt ??= now;
                    if (!string.IsNullOrWhiteSpace(data.CancellationReason)) sub.CancellationReason = data.CancellationReason;
                }
                else if (effectiveTargetStatus == SubscriptionStatus.Ended)
                {
                    sub.EndedAt ??= now;
                    sub.NextBillingDate = null;
                }

                sub.DateUpdated = now;
                await db.SaveChangesAsync(ct);
                return sub;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        if (!ignoredTerminal)
        {
            switch (effectiveTargetStatus)
            {
                case SubscriptionStatus.Cancelled when previousStatus != SubscriptionStatus.Cancelled:
                    await notificationPublisher.PublishAsync(new SubscriptionCancelledNotification(updated, updated.CancelAtPeriodEnd, data.CancellationReason), ct);
                    break;
                case SubscriptionStatus.Paused when previousStatus != SubscriptionStatus.Paused:
                    await notificationPublisher.PublishAsync(new SubscriptionPausedNotification(updated), ct);
                    break;
                case SubscriptionStatus.Active when previousStatus == SubscriptionStatus.Paused || (previousCancelAtPeriodEnd && !updated.CancelAtPeriodEnd):
                    await notificationPublisher.PublishAsync(new SubscriptionResumedNotification(updated), ct);
                    break;
                case SubscriptionStatus.Ended when previousStatus != SubscriptionStatus.Ended:
                    await notificationPublisher.PublishAsync(new SubscriptionEndedNotification(updated), ct);
                    break;
            }
        }

        result.ResultObject = updated;
        return result;
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault, bool IsMultiStoreActive)?> ResolveStoreScopeMetadataAsync(
        Guid? storeId,
        CancellationToken ct)
    {
        if (storeContext == null || !storeId.HasValue || storeId.Value == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var meta = await scope.ExecuteWithContextAsync(async db =>
        {
            var storeMeta = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => s.Id == storeId.Value)
                .Select(s => new { s.StoreKey, s.IsDefault })
                .FirstOrDefaultAsync(ct);
            var isMultiStoreActive = await db.MerchelloStores
                .AsNoTracking()
                .CountAsync(s => s.IsActive, ct) > 1;
            return (storeMeta?.StoreKey, storeMeta?.IsDefault ?? false, isMultiStoreActive);
        });
        scope.Complete();

        return (storeId.Value, meta.StoreKey, meta.Item2, meta.isMultiStoreActive || !meta.Item2);
    }

    private async Task<Subscription?> TryLoadDuplicateRenewalSubscriptionAsync(
        string alias,
        string providerSubscriptionId,
        string? providerInvoiceId,
        string? transactionId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerInvoiceId) && string.IsNullOrWhiteSpace(transactionId))
        {
            return null;
        }

        using var verifyScope = efCoreScopeProvider.CreateScope();
        var confirmedSub = await verifyScope.ExecuteWithContextAsync(async db =>
        {
            var sub = await db.Subscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(
                    s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == providerSubscriptionId,
                    ct);
            if (sub == null)
            {
                return null;
            }

            bool alreadyRecorded;
            if (!string.IsNullOrWhiteSpace(providerInvoiceId))
            {
                alreadyRecorded = await db.SubscriptionInvoices
                    .AsNoTracking()
                    .AnyAsync(
                        si => si.SubscriptionId == sub.Id && si.ProviderInvoiceId == providerInvoiceId,
                        ct);
            }
            else
            {
                alreadyRecorded = await (
                    from si in db.SubscriptionInvoices.AsNoTracking()
                    join p in db.Payments.AsNoTracking() on si.InvoiceId equals p.InvoiceId
                    where si.SubscriptionId == sub.Id &&
                          (p.TransactionId == transactionId || p.WebhookEventId == transactionId)
                    select si.Id)
                    .AnyAsync(ct);
            }

            return alreadyRecorded ? sub : null;
        });
        verifyScope.Complete();
        return confirmedSub;
    }

    private static bool HasSubscriptionTaxIncludedInRenewal(Subscription subscription)
    {
        if (subscription.ExtendedData == null ||
            !subscription.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal, out var raw))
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

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            var message = current.Message;
            if (string.IsNullOrWhiteSpace(message))
            {
                continue;
            }

            if (message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("2601", StringComparison.Ordinal) ||
                message.Contains("2627", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInvoiceNumberUniqueViolation(DbUpdateException ex)
    {
        if (!IsUniqueConstraintViolation(ex))
        {
            return false;
        }

        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            var message = current.Message;
            if (!string.IsNullOrWhiteSpace(message) &&
                (message.Contains("InvoiceNumber", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("IX_merchelloInvoices_InvoiceNumber", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("IX_merchelloInvoices_StoreId_InvoiceNumber", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static SubscriptionListItemDto MapListItem(Subscription s) =>
        new()
        {
            Id = s.Id,
            StoreId = s.StoreId,
            CustomerId = s.CustomerId,
            CustomerEmail = s.Customer?.Email ?? string.Empty,
            CustomerName = s.Customer == null
                ? string.Empty
                : string.Join(" ", new[] { s.Customer.FirstName, s.Customer.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))),
            ProductId = s.ProductId,
            PlanName = s.PlanName,
            PaymentProviderAlias = s.PaymentProviderAlias,
            ProviderSubscriptionId = s.ProviderSubscriptionId,
            Status = s.Status,
            StatusLabel = s.Status.ToString(),
            BillingInterval = s.BillingInterval,
            BillingIntervalCount = s.BillingIntervalCount,
            Amount = s.Amount,
            CurrencyCode = s.CurrencyCode,
            AmountInStoreCurrency = s.AmountInStoreCurrency,
            Quantity = s.Quantity,
            HasTrial = s.HasTrial,
            TrialEndsAt = s.TrialEndsAt,
            CurrentPeriodStart = s.CurrentPeriodStart,
            CurrentPeriodEnd = s.CurrentPeriodEnd,
            NextBillingDate = s.NextBillingDate,
            CancelAtPeriodEnd = s.CancelAtPeriodEnd,
            IsPaused = s.IsPaused,
            DateCreated = s.DateCreated
        };

    private static SubscriptionDetailDto MapDetail(Subscription s)
    {
        var dto = new SubscriptionDetailDto
        {
            Id = s.Id,
            StoreId = s.StoreId,
            CustomerId = s.CustomerId,
            CustomerEmail = s.Customer?.Email ?? string.Empty,
            CustomerName = s.Customer == null
                ? string.Empty
                : string.Join(" ", new[] { s.Customer.FirstName, s.Customer.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))),
            ProductId = s.ProductId,
            PlanName = s.PlanName,
            PaymentProviderAlias = s.PaymentProviderAlias,
            ProviderSubscriptionId = s.ProviderSubscriptionId,
            ProviderCustomerId = s.ProviderCustomerId,
            ProviderPlanId = s.ProviderPlanId,
            SavedPaymentMethodId = s.SavedPaymentMethodId,
            Status = s.Status,
            StatusLabel = s.Status.ToString(),
            BillingInterval = s.BillingInterval,
            BillingIntervalCount = s.BillingIntervalCount,
            Amount = s.Amount,
            CurrencyCode = s.CurrencyCode,
            AmountInStoreCurrency = s.AmountInStoreCurrency,
            Quantity = s.Quantity,
            HasTrial = s.HasTrial,
            TrialEndsAt = s.TrialEndsAt,
            CurrentPeriodStart = s.CurrentPeriodStart,
            CurrentPeriodEnd = s.CurrentPeriodEnd,
            NextBillingDate = s.NextBillingDate,
            CancelAtPeriodEnd = s.CancelAtPeriodEnd,
            CancelledAt = s.CancelledAt,
            EndedAt = s.EndedAt,
            CancellationReason = s.CancellationReason,
            IsPaused = s.IsPaused,
            PausedAt = s.PausedAt,
            ResumeAt = s.ResumeAt,
            DateCreated = s.DateCreated,
            DateUpdated = s.DateUpdated,
            Invoices = (s.SubscriptionInvoices ?? [])
                .OrderByDescending(si => si.DateCreated)
                .Select(si => new SubscriptionInvoiceDto
                {
                    Id = si.Id,
                    InvoiceId = si.InvoiceId,
                    InvoiceNumber = si.Invoice?.InvoiceNumber,
                    Total = si.Invoice?.Total,
                    CurrencyCode = si.Invoice?.CurrencyCode,
                    PeriodStart = si.PeriodStart,
                    PeriodEnd = si.PeriodEnd,
                    ProviderInvoiceId = si.ProviderInvoiceId,
                    DateCreated = si.DateCreated
                })
                .ToList()
        };
        return dto;
    }

    public async Task<bool> IsSubscriptionInActiveStoreAsync(
        string paymentProviderAlias,
        string providerSubscriptionId,
        CancellationToken ct = default)
    {
        if (storeContext == null || storeContext.IsAllStoresScope ||
            string.IsNullOrWhiteSpace(paymentProviderAlias) ||
            string.IsNullOrWhiteSpace(providerSubscriptionId))
        {
            return true;
        }

        var alias = paymentProviderAlias.Trim().ToLowerInvariant();
        var subId = providerSubscriptionId.Trim();

        using var scope = efCoreScopeProvider.CreateScope();
        var subStoreRow = await scope.ExecuteWithContextAsync(async db =>
            await db.Subscriptions
                .AsNoTracking()
                .Where(s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == subId)
                .Select(s => new { s.Id, s.StoreId })
                .FirstOrDefaultAsync(ct));
        scope.Complete();

        if (subStoreRow == null)
        {
            return true;
        }

        return subStoreRow.StoreId.MatchesStoreScope(storeContext);
    }
}
