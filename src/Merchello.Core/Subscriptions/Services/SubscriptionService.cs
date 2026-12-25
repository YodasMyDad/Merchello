using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.ExchangeRates.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Helpers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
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
    IInvoiceNumberGenerator? invoiceNumberGenerator = null,
    IInventoryService? inventoryService = null,
    IDigitalProductService? digitalProductService = null,
    IFulfilmentSubmissionService? fulfilmentSubmissionService = null,
    IShippingCostResolver? shippingCostResolver = null,
    ITaxProviderManager? taxProviderManager = null,
    ITaxCalculationService? taxCalculationService = null,
    IAuditTrailService? auditTrailService = null,
    ISubscriptionRenewalQuoteService? renewalQuoteService = null) : ISubscriptionService
{
    private readonly ISubscriptionRenewalQuoteService _renewalQuotes = renewalQuoteService ?? new SubscriptionRenewalQuoteService(
        efCoreScopeProvider,
        currencyService,
        shippingCostResolver,
        taxService,
        taxProviderManager,
        taxCalculationService,
        storeSettingsService,
        exchangeRateCache);

    private const int MaxInvoiceNumberRetryAttempts = 5;
    private const int MaxShippingAddressJsonLength = 2000;

    // Also finds the entries of earlier versions, see WasQuantityChangedAsync
    private const string QuantityAuditDescription = "Subscription quantity updated";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InvoiceNumberLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly SemaphoreSlim[] SubscriptionOperationLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GetInvoiceNumberLock(string prefix) =>
        InvoiceNumberLocks.GetOrAdd(prefix ?? string.Empty, _ => new SemaphoreSlim(1, 1));

    private static SemaphoreSlim GetSubscriptionLock(Guid subscriptionId) =>
        SubscriptionOperationLocks[(subscriptionId.GetHashCode() & int.MaxValue) % SubscriptionOperationLocks.Length];

    private static bool IsManualProvider(string? providerAlias) =>
        string.IsNullOrWhiteSpace(providerAlias) ||
        string.Equals(providerAlias.Trim(), Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase);

    public async Task<SubscriptionPageDto> QueryAsync(SubscriptionQueryParameters parameters, CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        var capabilitiesMap = await LoadProviderCapabilitiesMapAsync(ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Subscriptions
                .AsNoTracking()
                .Include(s => s.Customer)
                .Include(s => s.SellingPlan)
                .Include(s => s.Product)
                    .ThenInclude(p => p!.ProductRoot)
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
                if (parameters.CanSearchCustomerEmail)
                {
                    query = query.Where(s =>
                        s.PlanName.ToLower().Contains(term) ||
                        s.ProviderSubscriptionId.ToLower().Contains(term) ||
                        (s.Customer != null && s.Customer.Email.ToLower().Contains(term)));
                }
                else
                {
                    query = query.Where(s =>
                        s.PlanName.ToLower().Contains(term) ||
                        s.ProviderSubscriptionId.ToLower().Contains(term));
                }
            }

            var totalCount = await query.CountAsync(ct);
            var rows = await query
                .OrderByDescending(s => s.DateCreated)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            var paymentMethodLabels = await LoadSavedPaymentMethodLabelsAsync(db, rows, ct);
            var items = rows.Select(r => MapListItem(r, capabilitiesMap, paymentMethodLabels)).ToList();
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
                .Include(s => s.SellingPlan)
                .Include(s => s.Product)
                    .ThenInclude(p => p!.ProductRoot)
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
        if (sub == null) return null;

        var capabilitiesMap = await LoadProviderCapabilitiesMapAsync(ct);
        Dictionary<Guid, string>? paymentMethodLabels = null;
        if (sub.SavedPaymentMethodId.HasValue && sub.SavedPaymentMethodId.Value != Guid.Empty)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            paymentMethodLabels = await scope.ExecuteWithContextAsync(db =>
                LoadSavedPaymentMethodLabelsAsync(db, [sub], ct));
            scope.Complete();
        }

        return MapDetail(sub, capabilitiesMap, paymentMethodLabels);
    }

    public async Task<List<SubscriptionListItemDto>> GetByCustomerAsync(Guid customerId, CancellationToken ct = default)
    {
        if (customerId == Guid.Empty) return [];

        var capabilitiesMap = await LoadProviderCapabilitiesMapAsync(ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var (rows, paymentMethodLabels) = await scope.ExecuteWithContextAsync(async db =>
        {
            var list = await db.Subscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Include(s => s.Customer)
                .Include(s => s.SellingPlan)
                .Include(s => s.Product)
                    .ThenInclude(p => p!.ProductRoot)
                .Where(s => s.CustomerId == customerId)
                .OrderByDescending(s => s.DateCreated)
                .ToListAsync(ct);
            var labels = await LoadSavedPaymentMethodLabelsAsync(db, list, ct);
            return (list, labels);
        });
        scope.Complete();
        return rows.Select(r => MapListItem(r, capabilitiesMap, paymentMethodLabels)).ToList();
    }

    public async Task<List<SubscriptionListItemDto>> GetByInvoiceIdAsync(Guid invoiceId, CancellationToken ct = default)
    {
        if (invoiceId == Guid.Empty) return [];

        var capabilitiesMap = await LoadProviderCapabilitiesMapAsync(ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var (rows, paymentMethodLabels) = await scope.ExecuteWithContextAsync(async db =>
        {
            var subIds = await db.SubscriptionInvoices
                .AsNoTracking()
                .Where(si => si.InvoiceId == invoiceId)
                .Select(si => si.SubscriptionId)
                .Distinct()
                .ToListAsync(ct);

            if (subIds.Count == 0)
            {
                return (new List<Subscription>(), new Dictionary<Guid, string>());
            }

            var list = await db.Subscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Include(s => s.Customer)
                .Include(s => s.SellingPlan)
                .Include(s => s.Product)
                    .ThenInclude(p => p!.ProductRoot)
                .Where(s => subIds.Contains(s.Id))
                .OrderByDescending(s => s.DateCreated)
                .ToListAsync(ct);
            var labels = await LoadSavedPaymentMethodLabelsAsync(db, list, ct);
            return (list, labels);
        });
        scope.Complete();

        return rows.Select(r => MapListItem(r, capabilitiesMap, paymentMethodLabels)).ToList();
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

        var roundedMrr = currencyService.Round(mrr, storeCurrency);
        return new SubscriptionMetricsDto
        {
            ActiveCount = subs.Count(s => s.Status == SubscriptionStatus.Active && !s.IsPaused),
            TrialingCount = subs.Count(s => s.Status == SubscriptionStatus.Trialing && !s.IsPaused),
            PastDueCount = subs.Count(s => s.Status == SubscriptionStatus.PastDue),
            PausedCount = subs.Count(s => s.Status == SubscriptionStatus.Paused || s.IsPaused),
            CancelledCount = subs.Count(s => s.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended),
            UnpaidCount = subs.Count(s => s.Status == SubscriptionStatus.Unpaid),
            MonthlyRecurringRevenueInStoreCurrency = roundedMrr,
            AnnualRecurringRevenueInStoreCurrency = currencyService.Round(mrr * 12m, storeCurrency),
            StoreCurrencyCode = storeCurrency
        };
    }

    public async Task<CrudResult<Subscription>> CreateSubscriptionAsync(CreateSubscriptionParameters parameters, CancellationToken ct = default)
    {
        var result = new CreateSubscriptionResult();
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
        Customer loadedCustomer;
        Product loadedProduct;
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
                var sellingPlan = parameters.SellingPlanId.HasValue && parameters.SellingPlanId.Value != Guid.Empty
                    ? await db.SellingPlans.AsNoTracking().FirstOrDefaultAsync(sp => sp.Id == parameters.SellingPlanId.Value, ct)
                    : null;
                var initialOrder = parameters.InitialInvoiceId.HasValue
                    ? await db.Invoices.AsNoTracking()
                        .Where(i => i.Id == parameters.InitialInvoiceId.Value)
                        .Select(i => new { i.BillingAddress, i.ExtendedData })
                        .FirstOrDefaultAsync(ct)
                    : null;
                return (Customer: customer, Product: product, SellingPlan: sellingPlan, InitialOrder: initialOrder);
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

            loadedCustomer = snapshot.Customer;
            loadedProduct = snapshot.Product;
            var buyer = SubscriptionBuyer.Resolve(
                snapshot.Customer.Id,
                snapshot.Customer,
                snapshot.InitialOrder?.BillingAddress,
                snapshot.InitialOrder?.ExtendedData) ?? snapshot.Customer;
            customerEmail = buyer.Email;
            customerName = string.Join(" ", new[] { buyer.FirstName, buyer.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
            customerTaxExempt = snapshot.Customer.TaxExempt &&
                                (ReferenceEquals(buyer, snapshot.Customer) ||
                                 InvoiceTaxShippingHelper.IsInvoiceTaxExempt(snapshot.InitialOrder?.ExtendedData ?? []));
            productName = parameters.PlanName ?? snapshot.Product.Name ?? snapshot.Product.ProductRoot?.RootName ?? "Subscription";
            var effectiveProductPrice = snapshot.Product.GetEffectiveSalePricing().EffectivePrice;
            if (parameters.UnitAmount.HasValue)
            {
                defaultAmount = parameters.UnitAmount.Value;
            }
            else if (snapshot.SellingPlan != null)
            {
                var (_, recurringUnitPrice, _) = SellingPlanPricingHelper.ComputePrices(
                    effectiveProductPrice,
                    snapshot.SellingPlan.PricingAdjustmentType,
                    snapshot.SellingPlan.PricingAdjustmentValue,
                    snapshot.SellingPlan.TrialDays,
                    snapshot.SellingPlan.IsZeroUpfrontTrial,
                    storeCurrency,
                    currencyService);
                defaultAmount = recurringUnitPrice;
            }
            else
            {
                defaultAmount = effectiveProductPrice;
            }
            effectiveInterval = parameters.BillingInterval
                ?? snapshot.SellingPlan?.BillingInterval
                ?? snapshot.Product.ProductRoot?.SubscriptionBillingInterval
                ?? BillingInterval.Monthly;
            effectiveIntervalCount = Math.Max(1, parameters.BillingIntervalCount
                ?? snapshot.SellingPlan?.BillingIntervalCount
                ?? snapshot.Product.ProductRoot?.SubscriptionBillingIntervalCount
                ?? 1);
            effectiveTrialDays = parameters.TrialDays
                ?? snapshot.SellingPlan?.TrialDays
                ?? snapshot.Product.ProductRoot?.SubscriptionTrialDays;

            configuredProviderPlanId = parameters.ProviderPlanId;
            if (string.IsNullOrWhiteSpace(configuredProviderPlanId) && snapshot.SellingPlan != null)
            {
                var providerAliasLower = parameters.PaymentProviderAlias.Trim().ToLowerInvariant();
                configuredProviderPlanId = providerAliasLower switch
                {
                    "stripe" => snapshot.SellingPlan.StripePriceId,
                    "paypal" => snapshot.SellingPlan.PayPalPlanId,
                    "braintree" => snapshot.SellingPlan.BraintreePlanId,
                    _ => null
                };
            }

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
            trialEndsAt: initialTrialEndsAt,
            sellingPlanId: parameters.SellingPlanId,
            shippingAddress: CloneAddressOrNull(parameters.ShippingAddress));

        if (parameters.InitialShippingCost is > 0m)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingCost] = parameters.InitialShippingCost.Value;
        }

        preFlightSubscription.SetRenewalShipping(parameters.RenewalShipping);
        if (parameters.PricesIncludeTax.HasValue)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.LinePricesIncludeTax] = parameters.PricesIncludeTax.Value;
        }

        if (taxIncludedInRenewal)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal] = true;
        }

        if (parameters.InitialLineItemId.HasValue && parameters.InitialLineItemId.Value != Guid.Empty)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionInitialLineItemId] =
                parameters.InitialLineItemId.Value.ToString();
        }

        if (parameters.WarehouseId.HasValue && parameters.WarehouseId.Value != Guid.Empty)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionWarehouseId] =
                parameters.WarehouseId.Value.ToString();
        }

        if (parameters.ShippingOptionId.HasValue && parameters.ShippingOptionId.Value != Guid.Empty)
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingOptionId] =
                parameters.ShippingOptionId.Value.ToString();
        }

        if (!string.IsNullOrWhiteSpace(parameters.ShippingProviderKey))
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingProviderKey] =
                parameters.ShippingProviderKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(parameters.ShippingServiceCode))
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingServiceCode] =
                parameters.ShippingServiceCode.Trim();
        }

        if (!string.IsNullOrWhiteSpace(parameters.ShippingServiceName))
        {
            preFlightSubscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingServiceName] =
                parameters.ShippingServiceName.Trim();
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
            var providerMetadata = new Dictionary<string, string>();
            if (parameters.InitialInvoiceId.HasValue && parameters.InitialInvoiceId.Value != Guid.Empty)
            {
                providerMetadata["invoiceId"] = parameters.InitialInvoiceId.Value.ToString("N");
                var lineKey = parameters.InitialLineItemId.HasValue && parameters.InitialLineItemId.Value != Guid.Empty
                    ? parameters.InitialLineItemId.Value.ToString("N")
                    : parameters.ProductId.ToString("N");
                var attemptKey = parameters.Attempt > 1 ? $"-{parameters.Attempt}" : string.Empty;
                providerMetadata["idempotencyKey"] = $"sub-create-{parameters.InitialInvoiceId.Value:N}-{lineKey}{attemptKey}";
            }

            if (parameters.InitialLineItemId.HasValue && parameters.InitialLineItemId.Value != Guid.Empty)
            {
                providerMetadata["initialLineItemId"] = parameters.InitialLineItemId.Value.ToString("N");
            }

            // A price that is managed at the provider may contain delivery already, so it is never added there
            var terms = preFlightSubscription.GetRenewalShipping();
            var shippingAmount = terms is { Mode: RenewalShippingMode.Charged, Amount: > 0m }
                ? currencyService.Round(terms.Amount, effectiveCurrency)
                : 0m;
            if (shippingAmount > 0m && HasProviderManagedPrice(providerAlias, effectiveProviderPlanId))
            {
                shippingAmount = 0m;
                preFlightSubscription.SetRenewalShipping(terms! with { Mode = RenewalShippingMode.InPlanPrice, Amount = 0m });
            }

            var isOneAmount = shippingAmount > 0m && subProvider.SubscriptionCapabilities?.SupportsRenewalShipping != true;
            if (shippingAmount > 0m)
            {
                preFlightSubscription.SetRenewalShipping(terms! with { Amount = shippingAmount, IsBilledAsOneAmount = true });
            }

            result.IsRetrySafe = subProvider.SubscriptionCapabilities?.SupportsSafeCreateRetry == true;
            var providerRequest = new CreateProviderSubscriptionRequest
            {
                CustomerId = parameters.CustomerId,
                CustomerEmail = customerEmail,
                CustomerName = customerName,
                ProviderCustomerId = effectiveProviderCustomerId,
                ProviderPaymentMethodId = parameters.ProviderPaymentMethodId,
                ProductId = parameters.ProductId,
                PlanName = effectivePlanName,
                ProviderPlanId = effectiveProviderPlanId,
                UnitAmount = isOneAmount
                    ? currencyService.Round((effectiveAmount * effectiveQty) + shippingAmount, effectiveCurrency)
                    : effectiveAmount,
                CurrencyCode = effectiveCurrency,
                Quantity = isOneAmount ? 1 : effectiveQty,
                ShippingAmount = shippingAmount > 0m && !isOneAmount ? shippingAmount : null,
                IsRetry = parameters.IsRetry,
                Attempt = parameters.Attempt,
                BillingInterval = finalInterval,
                BillingIntervalCount = finalIntervalCount,
                TrialDays = effectiveTrialDays,
                FirstBillingDateUtc = parameters.FirstBillingDateUtc,
                ReturnUrl = parameters.ReturnUrl,
                CancelUrl = parameters.CancelUrl,
                Metadata = providerMetadata
            };

            try
            {
                providerResult = await subProvider.CreateSubscriptionAsync(providerRequest, ct);
            }
            catch (Exception ex)
            {
                // The provider may have carried out the request before the error
                logger.LogError(ex, "Payment provider {Provider} threw while creating a subscription.", providerAlias);
                providerResult = ProviderSubscriptionResult.Unknown(
                    $"Payment provider '{providerAlias}' did not confirm whether the subscription was created.");
            }

            if (!providerResult.Success)
            {
                result.IsOutcomeUnknown = providerResult.IsOutcomeUnknown;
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
                : providerResult?.NextBillingDateUtc,
            sellingPlanId: preFlightSubscription.SellingPlanId,
            shippingAddress: CloneAddressOrNull(preFlightSubscription.ShippingAddress));

        foreach (var (key, value) in preFlightSubscription.ExtendedData)
        {
            subscription.ExtendedData[key] = value;
        }

        if (!string.IsNullOrWhiteSpace(providerResult?.ApprovalRedirectUrl))
        {
            subscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionApprovalRedirectUrl] = providerResult.ApprovalRedirectUrl;
        }

        // Once a remote provider has created a live subscription, do not allow request-abort cancellation
        // to abort local persistence and orphan the gateway subscription.
        var persistCt = providerResult != null ? CancellationToken.None : ct;

        try
        {
            using var writeScope = efCoreScopeProvider.CreateScope();
            var alreadyKnown = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                // A retry, or another server at the same time, gets the first subscription back from the provider. That one
                // may have been saved already.
                if (providerResult != null && await LoadKnownAsync(db) is { } known)
                {
                    return known;
                }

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
                return null;
            });
            writeScope.Complete();
            if (alreadyKnown != null)
            {
                result.ResultObject = alreadyKnown;
                return result;
            }
        }
        catch (Exception ex) when (providerResult != null)
        {
            if (ex is DbUpdateException dbException && IsUniqueConstraintViolation(dbException))
            {
                using var knownScope = efCoreScopeProvider.CreateScope();
                var known = await knownScope.ExecuteWithContextAsync(LoadKnownAsync);
                knownScope.Complete();
                if (known != null)
                {
                    result.ResultObject = known; // Another server saved it between the check and the insert
                    return result;
                }
            }

            logger.LogCritical(
                ex,
                "Subscription {ProviderSubscriptionId} exists at {Provider}, but could not be saved.",
                subscription.ProviderSubscriptionId,
                providerAlias);
            result.IsOutcomeUnknown = true;
            result.AddErrorMessage(
                $"Subscription {subscription.ProviderSubscriptionId} exists at '{providerAlias}', but could not be saved here.");
            return result;
        }

        // Hydrate detached navigations so email, webhook, and Automate handlers always have Customer/Product context.
        subscription.Customer = loadedCustomer;
        subscription.Product = loadedProduct;

        await PublishSafeAsync(subscription, s => new SubscriptionCreatedNotification(s));
        result.ResultObject = subscription;
        return result;

        async Task<Subscription?> LoadKnownAsync(MerchelloDbContext db)
        {
            var known = await db.Subscriptions
                .AsNoTracking()
                .Include(s => s.Customer)
                .Include(s => s.Product)
                .FirstOrDefaultAsync(
                    s => s.PaymentProviderAlias == providerAlias &&
                         s.ProviderSubscriptionId == subscription.ProviderSubscriptionId &&
                         s.CustomerId == parameters.CustomerId &&
                         s.ProductId == parameters.ProductId,
                    persistCt);
            return known != null &&
                   GetExtendedGuid(known, Constants.ExtendedDataKeys.SubscriptionInitialLineItemId) == (parameters.InitialLineItemId ?? Guid.Empty)
                ? known
                : null;
        }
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

        if (cancelAtPeriodEnd && existing.CancelAtPeriodEnd)
        {
            result.AddErrorMessage("Subscription is already scheduled to cancel at the end of the current billing period.");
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
                    .Include(s => s.Customer)
                    .Include(s => s.Product)
                    .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                if (sub == null) return null;

                var now = DateTime.UtcNow;
                sub.CancelAtPeriodEnd = effectiveCancelAtPeriodEnd;
                sub.CancelledAt = now;
                sub.CancellationReason = string.IsNullOrWhiteSpace(reason) ? sub.CancellationReason : reason.Trim();
                if (!effectiveCancelAtPeriodEnd)
                {
                    sub.Status = SubscriptionStatus.Cancelled;
                    sub.IsPaused = false;
                    sub.EndedAt = now;
                    sub.NextBillingDate = null;
                    ClearWaitingChange(sub);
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

        await PublishSafeAsync(updated, s => new SubscriptionCancelledNotification(s, effectiveCancelAtPeriodEnd, reason));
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
                    .Include(s => s.Customer)
                    .Include(s => s.Product)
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

        await PublishSafeAsync(updated, s => new SubscriptionPausedNotification(s, resumeAtUtc));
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

        var isPausedState = existing.Status == SubscriptionStatus.Paused || existing.IsPaused;
        var isScheduledCancelState = existing.Status is SubscriptionStatus.Active or SubscriptionStatus.Trialing && existing.CancelAtPeriodEnd;
        var canResume = isPausedState || isScheduledCancelState;
        if (!canResume)
        {
            result.AddErrorMessage($"Cannot resume a subscription in {existing.Status} status.");
            return result;
        }

        var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var gatewayMutated = false;
        ProviderSubscriptionResult? providerRes = null;
        var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
        if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
        {
            if (isPausedState && !subProvider.SubscriptionCapabilities.SupportsPause)
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support resuming paused subscriptions.");
                return result;
            }

            if (!isPausedState && isScheduledCancelState && !subProvider.SubscriptionCapabilities.SupportsCancelAtPeriodEnd)
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support undoing scheduled cancellations.");
                return result;
            }

            providerRes = await subProvider.ResumeSubscriptionAsync(existing.ProviderSubscriptionId, ct);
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
                    .Include(s => s.Customer)
                    .Include(s => s.Product)
                    .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                if (sub == null) return null;

                var now = DateTime.UtcNow;
                sub.IsPaused = false;
                // Preserve Trialing when undoing CancelAtPeriodEnd on an active trial
                if (sub.Status == SubscriptionStatus.Trialing && !isPausedState &&
                    (providerRes == null || providerRes.Status == SubscriptionStatus.Trialing))
                {
                    sub.Status = SubscriptionStatus.Trialing;
                }
                else
                {
                    sub.Status = providerRes?.Status is SubscriptionStatus.Trialing
                        ? SubscriptionStatus.Trialing
                        : SubscriptionStatus.Active;
                }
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

        await PublishSafeAsync(updated, s => new SubscriptionResumedNotification(s));
        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Subscription>> UpdateQuantityAsync(Guid subscriptionId, int quantity, CancellationToken ct = default) =>
        await UpdateQuantityAsync(new UpdateSubscriptionQuantityParameters { SubscriptionId = subscriptionId, Quantity = quantity }, ct);

    public async Task<SubscriptionRenewalChangeResult> UpdateQuantityAsync(
        UpdateSubscriptionQuantityParameters parameters,
        CancellationToken ct = default)
    {
        var subscriptionId = parameters.SubscriptionId;
        var quantity = parameters.Quantity;
        var result = new SubscriptionRenewalChangeResult();
        if (quantity < 1 || quantity > Constants.Basket.MaxLineItemQuantity)
        {
            result.AddErrorMessage($"Quantity must be between 1 and {Constants.Basket.MaxLineItemQuantity}.");
            return result;
        }

        var opLock = GetSubscriptionLock(subscriptionId);
        await opLock.WaitAsync(ct);
        try
        {
            var existing = await GetByIdAsync(subscriptionId, ct);
            if (existing == null)
            {
                result.AddErrorMessage("Subscription not found.");
                return result;
            }

            if (existing.Status is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing or SubscriptionStatus.Paused))
            {
                result.AddErrorMessage($"Cannot update quantity on a subscription in {existing.Status} status.");
                return result;
            }

            if (existing.Product != null && !existing.Product.AvailableForPurchase)
            {
                result.AddErrorMessage("This product is currently unavailable for purchase.");
                return result;
            }

            var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            var gatewayMutated = false;
            string? pendingApprovalUrl = null;
            string? unclearAnswer = null;
            var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
            if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
            {
                if (!subProvider.SubscriptionCapabilities.SupportsQuantityChange)
                {
                    result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support updating subscription quantity.");
                    return result;
                }

                if (await HasDoubtfulPriceAsync(existing, subProvider, ct))
                {
                    result.AddErrorMessage(
                        "The price of this subscription has to be checked first, so the quantity was not changed. Please contact the store.");
                    return result;
                }

                if (existing.GetRenewalShipping() is { Mode: RenewalShippingMode.Charged })
                {
                    return await UpdateQuantityWithShippingAsync(existing, subProvider, quantity, parameters.ConfirmedRenewalTotal, ct);
                }

                if (IsOtherTotal(result, existing, quantity, newShippingAmount: 0m, parameters.ConfirmedRenewalTotal))
                {
                    return result;
                }

                // The provider still bills the old quantity while a new one waits for approval, so there is nothing to change back
                if (quantity != existing.Quantity || !IsWaitingForApproval(existing))
                {
                    var providerRes = await subProvider.UpdateSubscriptionQuantityAsync(
                        existing.ProviderSubscriptionId,
                        quantity,
                        existing.Amount,
                        CancellationToken.None); // The provider may have changed it by the time the customer closes the page
                    if (providerRes is { Success: false, IsOutcomeUnknown: false })
                    {
                        result.AddErrorMessage(providerRes.ErrorMessage ?? "Payment provider failed to update quantity.");
                        return result;
                    }

                    pendingApprovalUrl = providerRes.ApprovalRedirectUrl;
                    unclearAnswer = providerRes.Success
                        ? null
                        : providerRes.ErrorMessage ?? "The payment provider did not confirm the new quantity. Please try again.";
                }

                gatewayMutated = true;
            }
            else if (!IsManualProvider(existing.PaymentProviderAlias))
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' is unavailable or does not support subscription updates.");
                return result;
            }
            else if (existing.GetRenewalShipping() is { Mode: RenewalShippingMode.Charged })
            {
                return await UpdateQuantityWithShippingAsync(existing, provider: null, quantity, parameters.ConfirmedRenewalTotal, ct);
            }

            var persistCt = gatewayMutated ? CancellationToken.None : ct;
            var previousQuantity = existing.Quantity;

            // Recalculate weight-tiered flat-rate shipping cost when quantity changes immediately on physical subscriptions
            decimal? recalculatedShippingCost = null;
            if (string.IsNullOrWhiteSpace(pendingApprovalUrl) &&
                unclearAnswer == null &&
                existing.Product?.ProductRoot?.IsDigitalProduct != true &&
                shippingCostResolver != null)
            {
                var savedShippingOptionId = GetExtendedGuid(existing, Constants.ExtendedDataKeys.SubscriptionShippingOptionId);
                var shipAddress = existing.ShippingAddress
                    ?? existing.SubscriptionInvoices?
                        .OrderByDescending(si => si.DateCreated)
                        .Select(si => si.Invoice?.ShippingAddress)
                        .FirstOrDefault(a => a != null);

                if (savedShippingOptionId != Guid.Empty && !string.IsNullOrWhiteSpace(shipAddress?.CountryCode))
                {
                    ShippingOption? flatOption;
                    using (var optScope = efCoreScopeProvider.CreateScope())
                    {
                        flatOption = await optScope.ExecuteWithContextAsync(async db =>
                            await db.ShippingOptions
                                .AsNoTracking()
                                .FirstOrDefaultAsync(so => so.Id == savedShippingOptionId && so.IsEnabled, persistCt));
                        optScope.Complete();
                    }

                    if (flatOption != null &&
                        (string.IsNullOrWhiteSpace(flatOption.ProviderKey) ||
                         string.Equals(flatOption.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase)))
                    {
                        var effectivePackages = existing.Product?.PackageConfigurations is { Count: > 0 } variantPackages
                            ? variantPackages
                            : existing.Product?.ProductRoot?.DefaultPackageConfigurations;
                        var unitWeightKg = effectivePackages?.Sum(p => Math.Max(0m, p.Weight)) ?? 0m;
                        decimal? totalWeightKg = unitWeightKg > 0m ? unitWeightKg * quantity : null;

                        var matchedStoreCost = shippingCostResolver.GetTotalShippingCost(
                            flatOption,
                            shipAddress.CountryCode!,
                            shipAddress.CountyState?.RegionCode,
                            weightKg: totalWeightKg,
                            postalCode: shipAddress.PostalCode);

                        if (matchedStoreCost.HasValue && matchedStoreCost.Value >= 0m)
                        {
                            var runtime = storeSettingsService != null
                                ? await storeSettingsService.GetRuntimeSettingsAsync(persistCt)
                                : null;
                            var storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? "USD";

                            if (string.Equals(existing.CurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
                            {
                                recalculatedShippingCost = currencyService.Round(matchedStoreCost.Value, existing.CurrencyCode);
                            }
                            else
                            {
                                var storeToSub = await exchangeRateCache.GetRateAsync(storeCurrency, existing.CurrencyCode, persistCt);
                                if (storeToSub is > 0m)
                                {
                                    recalculatedShippingCost = currencyService.Round(matchedStoreCost.Value * storeToSub.Value, existing.CurrencyCode);
                                }
                            }
                        }
                    }
                }
            }

            if (!gatewayMutated &&
                IsOtherTotal(
                    result,
                    existing,
                    quantity,
                    recalculatedShippingCost ?? existing.GetRenewalShippingAmount() ?? 0m,
                    parameters.ConfirmedRenewalTotal))
            {
                return result;
            }

            Subscription? updated = null;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                updated = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var sub = await db.Subscriptions
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                    if (sub == null) return null;

                    // When the gateway requires buyer re-approval (e.g. PayPal /revise), record pending quantity and
                    // approval URL instead of prematurely overwriting the active billed quantity.
                    if (unclearAnswer != null || !string.IsNullOrWhiteSpace(pendingApprovalUrl))
                    {
                        SetWaitingChange(
                            sub,
                            new PendingSubscriptionRenewalChange
                            {
                                Quantity = quantity,
                                Shipping = sub.GetRenewalShipping(),
                                RenewalTotal = currencyService.Round(sub.Amount * quantity, sub.CurrencyCode)
                            },
                            unclearAnswer == null ? pendingApprovalUrl : null);
                    }
                    else
                    {
                        var replacedTerms = sub.GetRenewalTerms();
                        SetAsideWaitingChange(sub);
                        sub.Quantity = quantity;
                        if (recalculatedShippingCost.HasValue)
                        {
                            sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingCost] = recalculatedShippingCost.Value;
                        }

                        sub.KeepReplacedRenewalTerms(replacedTerms, DateTime.UtcNow);
                    }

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

            if (unclearAnswer != null)
            {
                result.AddErrorMessage(unclearAnswer);
                return result;
            }

            await LogSubscriptionAuditAsync(
                updated,
                QuantityAuditDescription,
                $"Subscription quantity changed from {previousQuantity} to {quantity}.",
                new Dictionary<string, object> { ["previousQuantity"] = previousQuantity, ["newQuantity"] = quantity });

            result.ResultObject = updated;
            return result;
        }
        finally
        {
            opLock.Release();
        }
    }

    /// <summary>
    /// The quantity of a subscription that charges delivery. The new amount is known before the provider is asked.
    /// </summary>
    private async Task<SubscriptionRenewalChangeResult> UpdateQuantityWithShippingAsync(
        Subscription existing,
        ISubscriptionPaymentProvider? provider,
        int quantity,
        decimal? confirmedRenewalTotal,
        CancellationToken ct)
    {
        var result = new SubscriptionRenewalChangeResult();
        var terms = existing.GetRenewalShipping()!;
        var address = existing.ShippingAddress;
        var newTerms = terms with { Quantity = quantity };
        if (!string.IsNullOrWhiteSpace(address?.CountryCode))
        {
            var option = await LoadFlatRateAsync(GetExtendedGuid(existing, Constants.ExtendedDataKeys.SubscriptionShippingOptionId), ct);
            var requote = await RequoteShippingAsync(new RequoteRenewalShippingParameters
            {
                Subscription = existing,
                Current = terms,
                CurrentOption = option,
                CurrentAddress = address,
                NewOption = option,
                NewAddress = address,
                NewQuantity = quantity
            }, ct);
            if (requote.Terms == null)
            {
                result.AddErrorMessage(requote.Error ?? "We cannot deliver this quantity to the subscription's address.");
                return result;
            }

            newTerms = requote.Terms;
        }

        // A provider that cannot change one amount refuses it below, so there is nothing to agree to
        var isRefused = provider?.SubscriptionCapabilities.SupportsRenewalShipping == false &&
                        (terms.IsBilledAsOneAmount || newTerms.Amount > 0m);
        if (!isRefused && IsOtherTotal(result, existing, quantity, newTerms.Amount, confirmedRenewalTotal))
        {
            return result;
        }

        var change = await ChangeRenewalAsync(
            existing,
            provider,
            new RenewalChange(quantity, existing.Amount, newTerms, ShippingAddress: null, ShippingDetails: []),
            sub => { },
            QuantityAuditDescription,
            $"Subscription quantity changed from {existing.Quantity} to {quantity}.",
            new Dictionary<string, object> { ["previousQuantity"] = existing.Quantity, ["newQuantity"] = quantity },
            ct);
        result.ResultObject = change.ResultObject;
        result.Messages = change.Messages;
        return result;
    }

    private async Task<(SubscriptionRenewalShipping? Terms, string? Error)> RequoteShippingAsync(
        RequoteRenewalShippingParameters parameters,
        CancellationToken ct)
    {
        try
        {
            return (await _renewalQuotes.RequoteShippingAsync(parameters, ct), null);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Renewal delivery of subscription {SubscriptionId} could not be worked out.", parameters.Subscription.Id);
            return (null, "Unable to recalculate shipping cost in the subscription currency right now. Please try again shortly.");
        }
    }

    /// <summary>
    /// Has the provider bill the new amount, and only then saves the change. When the buyer has to approve it first, the
    /// subscription keeps its old terms until they do.
    /// </summary>
    private async Task<CrudResult<Subscription>> ChangeRenewalAsync(
        Subscription existing,
        ISubscriptionPaymentProvider? provider,
        RenewalChange change,
        Action<Subscription> applyOtherChanges,
        string auditDescription,
        string auditDetail,
        Dictionary<string, object>? auditData,
        CancellationToken ct)
    {
        var result = new CrudResult<Subscription>();
        var oldTerms = existing.GetRenewalShipping()!;
        var oldTotal = currencyService.Round((existing.Amount * existing.Quantity) + oldTerms.Amount, existing.CurrencyCode);
        var newTotal = currencyService.Round((change.UnitAmount * change.Quantity) + change.Shipping.Amount, existing.CurrencyCode);
        var isOneAmount = provider != null && (oldTerms.IsBilledAsOneAmount || change.Shipping.Amount > 0m);
        var newTerms = change.Shipping with { IsBilledAsOneAmount = isOneAmount };

        // After an unclear answer the provider may already bill another amount, so it has to be told the old one as well
        var hasUnclearAmount = existing.GetPendingRenewalChange() != null && !IsWaitingForApproval(existing);

        ProviderSubscriptionResult? providerResult = null;
        if (provider != null && isOneAmount && (newTotal != oldTotal || !oldTerms.IsBilledAsOneAmount || hasUnclearAmount))
        {
            if (!provider.SubscriptionCapabilities.SupportsRenewalShipping)
            {
                result.AddErrorMessage(
                    $"Payment provider '{existing.PaymentProviderAlias}' cannot change the renewal amount ({oldTotal} to {newTotal} {existing.CurrencyCode}), so this change is not possible. Please cancel and subscribe again.");
                return result;
            }

            providerResult = await provider.UpdateSubscriptionRenewalAmountAsync(
                new UpdateProviderSubscriptionAmountRequest
                {
                    ProviderSubscriptionId = existing.ProviderSubscriptionId,
                    ProductId = existing.ProductId,
                    PlanName = existing.PlanName,
                    UnitAmount = change.UnitAmount,
                    Quantity = change.Quantity,
                    ShippingAmount = change.Shipping.Amount,
                    CurrencyCode = existing.CurrencyCode,
                    BillingInterval = existing.BillingInterval,
                    BillingIntervalCount = existing.BillingIntervalCount
                },
                CancellationToken.None); // The provider may have changed it by the time the customer closes the page
        }
        else if (provider != null && !isOneAmount && (change.Quantity != existing.Quantity || hasUnclearAmount))
        {
            providerResult = await provider.UpdateSubscriptionQuantityAsync(
                existing.ProviderSubscriptionId,
                change.Quantity,
                change.UnitAmount,
                CancellationToken.None);
        }

        var isUnknown = providerResult is { Success: false, IsOutcomeUnknown: true };
        if (providerResult is { Success: false } && !isUnknown)
        {
            result.AddErrorMessage(providerResult.ErrorMessage ?? "Payment provider failed to update the renewal amount.");
            return result;
        }

        var approvalUrl = providerResult?.ApprovalRedirectUrl;
        var persistCt = providerResult != null ? CancellationToken.None : ct;
        Subscription? updated;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Include(s => s.Customer)
                    .Include(s => s.SellingPlan)
                    .Include(s => s.Product)
                        .ThenInclude(p => p!.ProductRoot)
                    .FirstOrDefaultAsync(s => s.Id == existing.Id, persistCt);
                if (sub == null) return null;

                // The old terms stay until the new amount is charged, or the provider reports it
                if (isUnknown || !string.IsNullOrWhiteSpace(approvalUrl))
                {
                    SetWaitingChange(
                        sub,
                        new PendingSubscriptionRenewalChange
                        {
                            ProviderPlanId = isOneAmount ? providerResult!.ProviderPlanId : null,
                            Quantity = change.Quantity,
                            Shipping = newTerms,
                            RenewalTotal = newTotal,
                            ShippingAddress = change.ShippingAddress,
                            ShippingDetails = change.ShippingDetails
                        },
                        isUnknown ? null : approvalUrl);
                }
                else
                {
                    var replacedTerms = sub.GetRenewalTerms();
                    // Only the address changes, at the same price, so a new quantity that waits for approval stays wanted
                    var keepsWaiting = providerResult == null &&
                                       change.ShippingAddress != null &&
                                       IsWaitingForApproval(sub) &&
                                       sub.GetPendingRenewalChange()?.ShippingAddress == null;
                    if (!keepsWaiting)
                    {
                        SetAsideWaitingChange(sub);
                    }

                    ApplyRenewalChange(sub, change.Quantity, newTerms, change.ShippingAddress, change.ShippingDetails);
                    applyOtherChanges(sub);
                    sub.KeepReplacedRenewalTerms(replacedTerms, DateTime.UtcNow);
                    if (!string.IsNullOrWhiteSpace(providerResult?.ProviderPlanId))
                    {
                        sub.ProviderPlanId = providerResult.ProviderPlanId;
                    }
                }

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

        if (isUnknown)
        {
            result.AddErrorMessage(providerResult!.ErrorMessage ?? "The payment provider did not confirm the new renewal amount. Please try again.");
            return result;
        }

        await LogSubscriptionAuditAsync(
            updated,
            auditDescription,
            string.IsNullOrWhiteSpace(approvalUrl) ? auditDetail : $"{auditDetail} The customer still has to approve the new amount.",
            auditData);
        result.ResultObject = updated;
        return result;
    }

    private static void ApplyRenewalChange(
        Subscription sub,
        int quantity,
        SubscriptionRenewalShipping? terms,
        Address? shippingAddress,
        Dictionary<string, string?> shippingDetails)
    {
        sub.Quantity = quantity;
        sub.SetRenewalShipping(terms);
        if (shippingAddress != null)
        {
            sub.ShippingAddress = shippingAddress;
        }

        ApplyShippingDetails(sub, shippingDetails);
    }

    private static void ClearWaitingChange(Subscription sub)
    {
        sub.SetPendingRenewalChange(null);
        sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionPendingQuantity);
        sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionApprovalRedirectUrl);
    }

    /// <summary>
    /// Whether the customer still has to approve a change at the provider. Any other change that is kept waits for an
    /// unclear answer of the provider.
    /// </summary>
    private static bool IsWaitingForApproval(Subscription sub) =>
        GetExtendedInt(sub, Constants.ExtendedDataKeys.SubscriptionPendingQuantity) > 0;

    /// <summary>
    /// The change that waits. Older versions only kept the quantity of a subscription that is not billed as one amount.
    /// </summary>
    private PendingSubscriptionRenewalChange? GetWaitingChange(Subscription sub)
    {
        if (sub.GetPendingRenewalChange() is { } pending)
        {
            return pending;
        }

        var quantity = GetExtendedInt(sub, Constants.ExtendedDataKeys.SubscriptionPendingQuantity);
        return quantity > 0 && quantity != sub.Quantity
            ? new PendingSubscriptionRenewalChange
            {
                Quantity = quantity,
                Shipping = sub.GetRenewalShipping(),
                RenewalTotal = currencyService.Round((sub.Amount * quantity) + (sub.GetRenewalShippingAmount() ?? 0m), sub.CurrencyCode)
            }
            : null;
    }

    /// <summary>
    /// Keeps a change until the customer approves it, or until the provider reports it when its answer was unclear.
    /// </summary>
    private void SetWaitingChange(Subscription sub, PendingSubscriptionRenewalChange change, string? approvalUrl)
    {
        SetAsideWaitingChange(sub, isUnclearAgain: string.IsNullOrWhiteSpace(approvalUrl));
        sub.SetPendingRenewalChange(change with { RequestedAtUtc = DateTime.UtcNow });
        if (string.IsNullOrWhiteSpace(approvalUrl))
        {
            return;
        }

        sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionPendingQuantity] = change.Quantity;
        sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionApprovalRedirectUrl] = approvalUrl;
    }

    /// <summary>
    /// The change that waits is no longer wanted, but it can still turn out to be what is charged: the provider may have made
    /// it, or the customer still uses the approval link.
    /// </summary>
    /// <param name="sub">The subscription.</param>
    /// <param name="isUnclearAgain">Whether the provider gave no clear answer to the next change either.</param>
    private void SetAsideWaitingChange(Subscription sub, bool isUnclearAgain = false)
    {
        var now = DateTime.UtcNow;
        var withdrawn = sub.GetWithdrawnRenewalChanges();
        if (GetWaitingChange(sub) is { } change)
        {
            withdrawn.RemoveAll(other =>
                other.ProviderPlanId == change.ProviderPlanId &&
                other.Quantity == change.Quantity &&
                other.RenewalTotal == change.RenewalTotal &&
                other.ShippingAddress?.CountryCode == change.ShippingAddress?.CountryCode);
            withdrawn.Insert(0, change with { WithdrawnAtUtc = now, IsUnclear = !IsWaitingForApproval(sub) });
            ClearWaitingChange(sub);
        }

        // The clear answer to the next change ends the doubt, except for a renewal that was billed before it
        if (!isUnclearAgain)
        {
            foreach (var unclear in withdrawn.Where(other => other is { IsUnclear: true, ConfirmedAtUtc: null }).Reverse())
            {
                sub.KeepUnclearRenewalTerms(sub.GetTermsAfter(unclear), now);
            }

            withdrawn.RemoveAll(other => other.IsUnclear);
        }

        sub.SetWithdrawnRenewalChanges(withdrawn);
    }

    private static void ApplyShippingDetails(Subscription sub, Dictionary<string, string?> shippingDetails)
    {
        foreach (var (key, value) in shippingDetails)
        {
            if (value == null)
            {
                sub.ExtendedData.Remove(key);
            }
            else
            {
                sub.ExtendedData[key] = value;
            }
        }
    }

    /// <summary>
    /// Applies a change that waited for the buyer, once the provider reports the new plan or charges the new amount. That can
    /// also be one that the customer took back: what is paid for is what they get. Returns whether nothing waits any more.
    /// </summary>
    private bool TryApplyPendingChange(
        Subscription sub,
        SubscriptionWebhookData data,
        decimal? renewalAmount,
        out PendingSubscriptionRenewalChange? confirmedWithdrawn)
    {
        confirmedWithdrawn = null;
        var now = DateTime.UtcNow;
        var replacedTerms = sub.GetRenewalTerms();
        var currentTotal = currencyService.Round(sub.GetRenewalTotal(), sub.CurrencyCode);
        var pending = GetWaitingChange(sub);
        if (pending != null && IsReported(pending))
        {
            Apply(pending);
            ClearWaitingChange(sub);
            return true;
        }

        // The price of earlier terms is more likely a renewal from then
        var withdrawn = sub.GetWithdrawnRenewalChanges();
        var index = withdrawn.FindIndex(change =>
            change.ConfirmedAtUtc == null &&
            (IsSamePlan(change)
                ? change.ProviderPlanId != sub.ProviderPlanId
                : change.RenewalTotal != currentTotal &&
                  IsReported(change) &&
                  !sub.GetReplacedRenewalTerms(now).Any(terms => GetTotal(terms) == change.RenewalTotal)));
        if (index >= 0)
        {
            var change = withdrawn[index];
            Apply(change);
            confirmedWithdrawn = withdrawn[index] = change with { ConfirmedAtUtc = now };
            sub.SetWithdrawnRenewalChanges(withdrawn);
            logger.LogWarning(
                "Subscription {SubscriptionId} now renews with quantity {Quantity} for {Total} {Currency}: this change was no longer wanted, but the payment provider charges for it.",
                sub.Id,
                change.Quantity,
                change.RenewalTotal,
                sub.CurrencyCode);
        }

        if (pending is { RequestedAtUtc: null })
        {
            sub.SetPendingRenewalChange(pending with { RequestedAtUtc = now });
        }

        return pending == null;

        bool IsSamePlan(PendingSubscriptionRenewalChange change) =>
            !string.IsNullOrWhiteSpace(change.ProviderPlanId) &&
            string.Equals(change.ProviderPlanId, data.ProviderPlanId, StringComparison.Ordinal);

        bool IsReported(PendingSubscriptionRenewalChange change) =>
            IsSamePlan(change) ||
            (string.IsNullOrWhiteSpace(change.ProviderPlanId) &&
             change.Shipping?.IsBilledAsOneAmount != true &&
             data.Quantity == change.Quantity) ||
            (renewalAmount.HasValue && renewalAmount == change.RenewalTotal && renewalAmount != currentTotal &&
             !IsBilledBefore(change) && !IsPriceOfAnotherChange(change));

        // Then the amount does not tell which of the two was made
        bool IsPriceOfAnotherChange(PendingSubscriptionRenewalChange change) =>
            sub.GetWithdrawnRenewalChanges()
                .Where(other => other.ConfirmedAtUtc == null)
                .Concat(pending != null ? [pending] : [])
                .Any(other => other.RenewalTotal == change.RenewalTotal &&
                              (other.Quantity != change.Quantity || GetCountry(other) != GetCountry(change)));

        string? GetCountry(PendingSubscriptionRenewalChange change) => (change.ShippingAddress ?? sub.ShippingAddress)?.CountryCode;

        // With a billing date, it is clear that the amount is for the same terms at an earlier time
        bool IsBilledBefore(PendingSubscriptionRenewalChange change) =>
            data.CurrentPeriodStartUtc != null &&
            sub.GetReplacedRenewalTerms(now).Any(terms =>
                GetTotal(terms) == change.RenewalTotal && SubscriptionPaidTerms.IsReplacedSinceBilling(terms, sub, data, now));

        decimal GetTotal(SubscriptionRenewalTerms terms) =>
            currencyService.Round((terms.UnitAmount * terms.Quantity) + terms.ShippingAmount, sub.CurrencyCode);

        void Apply(PendingSubscriptionRenewalChange change)
        {
            var shipping = change.ShippingAddress == null ? change.Shipping.SendTo(sub.GetRenewalShipping()) : change.Shipping;
            ApplyRenewalChange(sub, change.Quantity, shipping, change.ShippingAddress, change.ShippingDetails);
            sub.ProviderPlanId = change.ProviderPlanId ?? sub.ProviderPlanId;
            sub.KeepReplacedRenewalTerms(replacedTerms, now);
        }
    }

    private Task LogConfirmedWithdrawnAsync(Subscription subscription, PendingSubscriptionRenewalChange change) =>
        LogSubscriptionAuditAsync(
            subscription,
            "Subscription change applied after it was taken back",
            $"Renewals now charge {currencyService.FormatAmount(change.RenewalTotal, subscription.CurrencyCode)} for a quantity of {change.Quantity}.");

    /// <summary>
    /// Whether the price of one item may be wrong. Earlier versions saved the full price for all items as the price of one when
    /// Braintree reported a subscription as active, and a new quantity would then be charged with it.
    /// </summary>
    private async Task<bool> HasDoubtfulPriceAsync(Subscription existing, ISubscriptionPaymentProvider provider, CancellationToken ct)
    {
        if (!provider.SubscriptionCapabilities.ReportsRenewalTotal || existing.IsBilledAsOneAmount())
        {
            return false;
        }

        var total = currencyService.Round(existing.GetRenewalTotal(), existing.CurrencyCode);
        var known = await provider.GetProviderSubscriptionAsync(existing.ProviderSubscriptionId, ct);
        var isKnown = known is { Success: true, RenewalTotal: { } billed } &&
                      (billed == total || billed == GetWaitingChange(existing)?.RenewalTotal);
        if (isKnown && IsCheckedPrice(existing))
        {
            return false;
        }

        var soldFor = isKnown ? (await GetSoldItemAsync(existing, ct))?.UnitAmount : null;
        if (isKnown && !IsMultiple(existing.Amount, soldFor))
        {
            return false;
        }

        logger.LogWarning(
            "The quantity of subscription {SubscriptionId} was not changed because its price is in doubt: {UnitAmount} x {Quantity} here, {ProviderTotal} per renewal at {Provider}, sold for {SoldFor} each. Synchronize it in the Backoffice and compare it with the payment provider.",
            existing.Id,
            existing.Amount,
            existing.Quantity,
            known.RenewalTotal,
            existing.PaymentProviderAlias,
            soldFor);
        return true;
    }

    /// <summary>
    /// The provider charges 2, 3, ... times what the subscription was sold for. The mistake of an earlier version only reached
    /// the provider together with a new quantity. So the store raised the price itself when the price was right before this, or
    /// when the quantity never changed. The price is then no longer in doubt.
    /// </summary>
    private async Task ConfirmRaisedPriceAsync(Subscription before, decimal unitAmount, CancellationToken ct)
    {
        if ((unitAmount == before.Amount && IsCheckedPrice(before)) ||
            await GetSoldItemAsync(before, ct) is not { } sold ||
            !IsMultiple(unitAmount, sold.UnitAmount) ||
            (IsMultiple(before.Amount, sold.UnitAmount) &&
             !IsCheckedPrice(before) &&
             (before.Quantity != sold.Quantity || await WasQuantityChangedAsync(before.Id, ct))))
        {
            return;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == before.Id, ct);
                if (sub != null)
                {
                    sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionCheckedUnitAmount] = FormatUnitAmount(unitAmount);
                    sub.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }

                return true;
            });
            scope.Complete();
        }
    }

    private static bool IsCheckedPrice(Subscription subscription) =>
        GetExtendedString(subscription, Constants.ExtendedDataKeys.SubscriptionCheckedUnitAmount) == FormatUnitAmount(subscription.Amount);

    private async Task<bool> WasQuantityChangedAsync(Guid subscriptionId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var isChanged = await scope.ExecuteWithContextAsync(async db =>
            await db.AuditTrailEntries.AnyAsync(
                entry => entry.EntityType == "Subscription" &&
                         entry.EntityId == subscriptionId &&
                         entry.ActionDescription!.StartsWith(QuantityAuditDescription),
                ct));
        scope.Complete();
        return isChanged;
    }

    private static bool IsMultiple(decimal unitAmount, decimal? soldFor) =>
        soldFor > 0m && unitAmount >= soldFor * 2m && unitAmount % soldFor.Value == 0m;

    private static string FormatUnitAmount(decimal unitAmount) => unitAmount.ToString("0.####", CultureInfo.InvariantCulture);

    private async Task<(decimal UnitAmount, int Quantity)?> GetSoldItemAsync(Subscription existing, CancellationToken ct)
    {
        Invoice? invoice;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoice = await scope.ExecuteWithContextAsync(async db =>
            {
                var invoiceId = await db.SubscriptionInvoices
                    .AsNoTracking()
                    .Where(si => si.SubscriptionId == existing.Id)
                    .OrderBy(si => si.DateCreated)
                    .Select(si => si.InvoiceId)
                    .FirstOrDefaultAsync(ct);
                return await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
            });
            scope.Complete();
        }

        var sold = invoice == null
            ? []
            : SubscriptionRenewalQuoteService.GetSubscriptionLines(invoice).Where(item => item.Line.ProductId == existing.ProductId).ToList();
        try
        {
            return sold.Count > 0
                ? ((await _renewalQuotes.QuoteLineAsync(invoice!, sold[0].Order, sold[0].Line, ct)).UnitAmount, sold[0].Line.Quantity)
                : null;
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "The price that subscription {SubscriptionId} was sold for could not be worked out.", existing.Id);
            return null;
        }
    }

    private async Task<ShippingOption?> LoadFlatRateAsync(Guid shippingOptionId, CancellationToken ct)
    {
        if (shippingOptionId == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var option = await scope.ExecuteWithContextAsync(db => LoadSoldFlatRateAsync(db, shippingOptionId, ct));
        scope.Complete();
        return option;
    }

    /// <summary>
    /// The flat rate the subscription was sold with, also when it is no longer offered: its price is the one that was accepted.
    /// </summary>
    private static async Task<ShippingOption?> LoadSoldFlatRateAsync(MerchelloDbContext db, Guid shippingOptionId, CancellationToken ct)
    {
        var option = shippingOptionId == Guid.Empty
            ? null
            : await db.ShippingOptions
                .AsNoTracking()
                .Include(so => so.Warehouse)
                .FirstOrDefaultAsync(so => so.Id == shippingOptionId, ct);
        return option != null && IsFlatRate(option.ProviderKey) ? option : null;
    }

    private static bool IsSameText(string? first, string? second) =>
        string.Equals(first?.Trim() ?? string.Empty, second?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static bool IsFlatRate(string? shippingProviderKey) =>
        string.IsNullOrWhiteSpace(shippingProviderKey) ||
        string.Equals(shippingProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the provider bills a price that the merchant set there. Braintree always needs a plan, but the price that is
    /// sent replaces the plan's.
    /// </summary>
    private static bool HasProviderManagedPrice(string providerAlias, string? providerPlanId) =>
        !string.IsNullOrWhiteSpace(providerPlanId) &&
        !string.Equals(providerAlias, "braintree", StringComparison.OrdinalIgnoreCase);

    private sealed record RenewalChange(
        int Quantity,
        decimal UnitAmount,
        SubscriptionRenewalShipping Shipping,
        Address? ShippingAddress,
        Dictionary<string, string?> ShippingDetails);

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

    public async Task<CrudResult<Subscription>> UpdateShippingAddressAsync(
        Guid subscriptionId,
        Address shippingAddress,
        CancellationToken ct = default) =>
        await UpdateShippingAddressAsync(
            subscriptionId, shippingAddress, confirmedRenewalTotal: null, canAskForOldTerms: false, ct);

    public Task<SubscriptionRenewalChangeResult> UpdateShippingAddressAsync(
        UpdateSubscriptionShippingAddressParameters parameters,
        CancellationToken ct = default) =>
        UpdateShippingAddressAsync(
            parameters.SubscriptionId, parameters.ShippingAddress, parameters.ConfirmedRenewalTotal, canAskForOldTerms: true, ct);

    /// <param name="subscriptionId">The subscription.</param>
    /// <param name="shippingAddress">The new address.</param>
    /// <param name="confirmedRenewalTotal">The higher total that was agreed to.</param>
    /// <param name="canAskForOldTerms">
    /// Whether to ask as well when Merchello itself works out the renewals of a subscription without delivery terms. Code
    /// that was written before there was a question to answer relies on that change going through.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<SubscriptionRenewalChangeResult> UpdateShippingAddressAsync(
        Guid subscriptionId,
        Address shippingAddress,
        decimal? confirmedRenewalTotal,
        bool canAskForOldTerms,
        CancellationToken ct)
    {
        var result = new SubscriptionRenewalChangeResult();
        if (subscriptionId == Guid.Empty)
        {
            result.AddErrorMessage("Subscription ID is required.");
            return result;
        }

        var trimmedCountryCode = shippingAddress?.CountryCode?.Trim().ToUpperInvariant();
        var isPostalCodeOptional = !string.IsNullOrWhiteSpace(trimmedCountryCode) &&
            CheckoutValidator.PostalCodeOptionalCountries.Contains(trimmedCountryCode);

        if (shippingAddress == null ||
            string.IsNullOrWhiteSpace(shippingAddress.AddressOne) ||
            string.IsNullOrWhiteSpace(shippingAddress.TownCity) ||
            (!isPostalCodeOptional && string.IsNullOrWhiteSpace(shippingAddress.PostalCode)) ||
            string.IsNullOrWhiteSpace(trimmedCountryCode))
        {
            result.AddErrorMessage(isPostalCodeOptional
                ? "Street address, city, and country are required."
                : "Street address, city, postal code, and country are required.");
            return result;
        }

        var normalizedAddress = new Address
        {
            Name = shippingAddress.Name?.Trim(),
            Company = shippingAddress.Company?.Trim(),
            AddressOne = shippingAddress.AddressOne.Trim(),
            AddressTwo = string.IsNullOrWhiteSpace(shippingAddress.AddressTwo) ? null : shippingAddress.AddressTwo.Trim(),
            TownCity = shippingAddress.TownCity.Trim(),
            CountyState = new CountyState
            {
                Name = shippingAddress.CountyState?.Name?.Trim(),
                RegionCode = shippingAddress.CountyState?.RegionCode?.Trim().ToUpperInvariant()
            },
            Country = shippingAddress.Country?.Trim(),
            CountryCode = trimmedCountryCode,
            PostalCode = string.IsNullOrWhiteSpace(shippingAddress.PostalCode) ? string.Empty : shippingAddress.PostalCode.Trim(),
            Email = string.IsNullOrWhiteSpace(shippingAddress.Email) ? null : shippingAddress.Email.Trim(),
            Phone = string.IsNullOrWhiteSpace(shippingAddress.Phone) ? null : shippingAddress.Phone.Trim()
        };

        if (normalizedAddress.AddressOne.Length > 250 ||
            (normalizedAddress.AddressTwo?.Length ?? 0) > 250 ||
            normalizedAddress.TownCity.Length > 150 ||
            normalizedAddress.PostalCode.Length > 40 ||
            (normalizedAddress.Name?.Length ?? 0) > 200 ||
            (normalizedAddress.Company?.Length ?? 0) > 200 ||
            (normalizedAddress.Phone?.Length ?? 0) > 50 ||
            (normalizedAddress.Email?.Length ?? 0) > 254 ||
            JsonSerializer.Serialize(normalizedAddress).Length > MaxShippingAddressJsonLength)
        {
            result.AddErrorMessage("Shipping address fields exceed the maximum allowed length.");
            return result;
        }

        var opLock = GetSubscriptionLock(subscriptionId);
        await opLock.WaitAsync(ct);
        try
        {
            Subscription? existing;
            List<ShippingOption> candidateOptions;
            Guid savedWarehouseId;
            Guid savedShippingOptionId;
            Address? priorShippingAddress;
            bool? initialPricesIncludeTax;
            ShippingOption? soldOption;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                var data = await readScope.ExecuteWithContextAsync(async db =>
                {
                    var sub = await db.Subscriptions
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .Include(s => s.Customer)
                        .Include(s => s.Product)
                            .ThenInclude(p => p!.ProductRoot)
                                .ThenInclude(pr => pr!.ProductRootWarehouses)
                        .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
                    if (sub == null)
                    {
                        return (Sub: (Subscription?)null, Options: new List<ShippingOption>(), WhId: Guid.Empty, OptId: Guid.Empty, PriorAddr: (Address?)null, PricesIncludeTax: (bool?)null, SoldOption: (ShippingOption?)null);
                    }

                    Address? fallbackAddr = sub.ShippingAddress;
                    if (fallbackAddr == null || string.IsNullOrWhiteSpace(fallbackAddr.CountryCode))
                    {
                        fallbackAddr = await (
                            from si in db.SubscriptionInvoices.AsNoTracking()
                            join i in db.Invoices.AsNoTracking() on si.InvoiceId equals i.Id
                            where si.SubscriptionId == sub.Id
                            orderby si.DateCreated descending
                            select i.ShippingAddress)
                            .FirstOrDefaultAsync(ct);
                    }

                    var whId = GetExtendedGuid(sub, Constants.ExtendedDataKeys.SubscriptionWarehouseId);
                    var optId = GetExtendedGuid(sub, Constants.ExtendedDataKeys.SubscriptionShippingOptionId);

                    HashSet<Guid>? storeWarehouseSet = null;
                    List<Guid> storeOrderedWarehouses = [];
                    if (sub.StoreId.HasValue)
                    {
                        storeOrderedWarehouses = await db.MerchelloStoreWarehouses
                            .AsNoTracking()
                            .Where(sw => sw.StoreId == sub.StoreId.Value)
                            .OrderBy(sw => sw.SortOrder)
                            .Select(sw => sw.WarehouseId)
                            .ToListAsync(ct);
                        if (storeOrderedWarehouses.Count > 0)
                        {
                            storeWarehouseSet = storeOrderedWarehouses.ToHashSet();
                        }
                    }

                    var candidateWarehouseIds = new List<Guid>();
                    if (whId != Guid.Empty && (storeWarehouseSet == null || storeWarehouseSet.Contains(whId)))
                    {
                        candidateWarehouseIds.Add(whId);
                    }

                    if (sub.Product?.ProductRoot?.ProductRootWarehouses is { Count: > 0 } rootWhs)
                    {
                        foreach (var w in rootWhs.OrderBy(x => x.PriorityOrder).Select(x => x.WarehouseId))
                        {
                            if ((storeWarehouseSet == null || storeWarehouseSet.Contains(w)) && !candidateWarehouseIds.Contains(w))
                            {
                                candidateWarehouseIds.Add(w);
                            }
                        }
                    }

                    if (candidateWarehouseIds.Count == 0 && storeOrderedWarehouses.Count > 0)
                    {
                        candidateWarehouseIds = storeOrderedWarehouses;
                    }

                    var options = candidateWarehouseIds.Count > 0
                        ? await db.ShippingOptions
                            .AsNoTracking()
                            .Include(so => so.Warehouse)
                            .Where(so => candidateWarehouseIds.Contains(so.WarehouseId) && so.IsEnabled)
                            .ToListAsync(ct)
                        : [];

                    return (Sub: (Subscription?)sub, Options: options, WhId: whId, OptId: optId, PriorAddr: fallbackAddr,
                        PricesIncludeTax: await LoadPricesIncludeTaxAsync(db, sub, ct),
                        SoldOption: await LoadSoldFlatRateAsync(db, optId, ct));
                });
                readScope.Complete();

                existing = data.Sub;
                candidateOptions = data.Options;
                savedWarehouseId = data.WhId;
                savedShippingOptionId = data.OptId;
                priorShippingAddress = data.PriorAddr;
                initialPricesIncludeTax = data.PricesIncludeTax;
                soldOption = data.SoldOption;
            }

            if (existing == null)
            {
                result.AddErrorMessage("Subscription not found.");
                return result;
            }

            if (existing.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended)
            {
                result.AddErrorMessage($"Cannot update shipping address on a subscription in {existing.Status} status.");
                return result;
            }

            if (existing.Product?.ProductRoot?.IsDigitalProduct == true)
            {
                result.AddErrorMessage("Digital subscriptions do not have a shipping address.");
                return result;
            }

            var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var runtime = storeSettingsService != null ? await storeSettingsService.GetRuntimeSettingsAsync(ct) : null;
            var storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? "USD";
            // The price keeps the basis it was sold with, also when the store or its price list changed since then
            var pricesIncludeTax = initialPricesIncludeTax ?? runtime?.Merchello.PricesIncludeTax ?? false;
            // Between two regions of the home country a price that includes tax stays the same
            var enableCrossBorderDynamicVat = runtime != null &&
                (runtime.Merchello.ReplacesHomeTax(priorShippingAddress?.CountryCode) ||
                 runtime.Merchello.ReplacesHomeTax(normalizedAddress.CountryCode));
            var terms = existing.GetRenewalShipping() is { Mode: RenewalShippingMode.Charged } charged ? charged : null;

            // The correction of a name or a street. Whatever the merchant did to the delivery options since the sale, the
            // accepted price stays and the address is not refused.
            var isSameDestination = terms != null &&
                IsSameText(priorShippingAddress?.CountryCode, normalizedAddress.CountryCode) &&
                IsSameText(priorShippingAddress?.CountyState?.RegionCode, normalizedAddress.CountyState.RegionCode) &&
                priorShippingAddress!.IsSamePostalCode(normalizedAddress);

            // Guard cross-tax-jurisdiction moves whenever destination tax affects renewal pricing
            // (including 0%-tax / VAT-stripped initial subscriptions moving to a taxable jurisdiction).
            decimal? repricedManualAmount = null;
            bool? updatedTaxIncludedFlag = null;
            decimal? newProductTaxRate = null;
            if ((!pricesIncludeTax || enableCrossBorderDynamicVat || terms != null) &&
                existing.Customer?.TaxExempt != true &&
                existing.Product?.ProductRoot?.TaxGroupId is { } taxGroupId &&
                taxGroupId != Guid.Empty &&
                taxService != null &&
                !string.IsNullOrWhiteSpace(priorShippingAddress?.CountryCode))
            {
                var previousTaxRate = await taxService.GetApplicableRateAsync(
                    taxGroupId,
                    priorShippingAddress.CountryCode!,
                    priorShippingAddress.CountyState?.RegionCode,
                    ct);
                var newTaxRate = await taxService.GetApplicableRateAsync(
                    taxGroupId,
                    normalizedAddress.CountryCode!,
                    normalizedAddress.CountyState?.RegionCode,
                    ct);

                if (previousTaxRate != newTaxRate)
                {
                    newProductTaxRate = newTaxRate;
                }

                if (previousTaxRate != newTaxRate && (!pricesIncludeTax || enableCrossBorderDynamicVat))
                {
                    if (!IsManualProvider(existing.PaymentProviderAlias))
                    {
                        result.AddErrorMessage(
                            $"Changing the shipping address to a different tax jurisdiction ({previousTaxRate:0.####}% to {newTaxRate:0.####}%) is not supported on '{existing.PaymentProviderAlias}' subscriptions because the recurring gateway plan cannot be repriced automatically. Please cancel and resubscribe with the new shipping address.");
                        return result;
                    }

                    var wasTaxIncluded = existing.IsTaxIncludedInRenewal();
                    var baseNet = wasTaxIncluded && previousTaxRate > 0m
                        ? existing.Amount / (1m + (previousTaxRate / 100m))
                        : existing.Amount;
                    repricedManualAmount = newTaxRate > 0m
                        ? currencyService.Round(baseNet * (1m + (newTaxRate / 100m)), existing.CurrencyCode)
                        : currencyService.Round(baseNet, existing.CurrencyCode);
                    updatedTaxIncludedFlag = newTaxRate > 0m;
                }
            }

            Guid? resolvedWarehouseId = savedWarehouseId != Guid.Empty ? savedWarehouseId : null;
            Guid? resolvedOptionId = savedShippingOptionId != Guid.Empty ? savedShippingOptionId : null;
            string? resolvedServiceName = null;
            string? resolvedProviderKey = null;
            decimal? recalculatedShippingCost = null;
            var clearStaleFlatRateMetadata = false;
            ShippingOption? newFlatRate = null;

            // A carrier's rate was accepted at checkout and cannot be asked for again here, so that delivery and its price stay
            var savedProviderKey = GetExtendedString(existing, Constants.ExtendedDataKeys.SubscriptionShippingProviderKey);
            var keepsCarrier = terms != null &&
                !IsFlatRate(savedProviderKey) &&
                !string.Equals(savedProviderKey, "local-pickup", StringComparison.OrdinalIgnoreCase);

            var effectivePackages = existing.Product?.PackageConfigurations is { Count: > 0 } variantPackages
                ? variantPackages
                : existing.Product?.ProductRoot?.DefaultPackageConfigurations;
            var unitWeightKg = effectivePackages?.Sum(p => Math.Max(0m, p.Weight)) ?? 0m;
            decimal? totalWeightKg = unitWeightKg > 0m ? unitWeightKg * Math.Max(1, existing.Quantity) : null;

            if (shippingCostResolver != null && candidateOptions.Count > 0)
            {
                var regionCode = normalizedAddress.CountyState?.RegionCode;
                var servableOptions = candidateOptions
                    .Where(o => o.Warehouse == null || o.Warehouse.CanServeRegion(normalizedAddress.CountryCode!, regionCode))
                    .ToList();

                if (servableOptions.Count == 0 && !isSameDestination)
                {
                    result.AddErrorMessage("We cannot ship this subscription to the selected country or region.");
                    return result;
                }

                var flatRateOptions = servableOptions
                    .Where(o => string.IsNullOrWhiteSpace(o.ProviderKey) ||
                                string.Equals(o.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (keepsCarrier)
                {
                    resolvedOptionId = null;
                }
                else if (flatRateOptions.Count > 0)
                {
                    // Where delivery is charged, a correction of the address must not pick another option and price
                    var orderedFlat = flatRateOptions
                        .OrderByDescending(o => terms != null && o.Id == savedShippingOptionId)
                        .ThenByDescending(o => shippingCostResolver.ResolveBaseCost(
                            o.ShippingCosts,
                            normalizedAddress.CountryCode!,
                            regionCode,
                            fixedCostFallback: null).HasValue)
                        .ThenByDescending(o => o.Id == savedShippingOptionId)
                        .ThenByDescending(o => o.WarehouseId == savedWarehouseId)
                        .ToList();

                    ShippingOption? matchedOption = null;
                    decimal? matchedStoreCost = null;
                    foreach (var opt in orderedFlat)
                    {
                        var cost = shippingCostResolver.GetTotalShippingCost(
                            opt,
                            normalizedAddress.CountryCode!,
                            regionCode,
                            weightKg: totalWeightKg,
                            postalCode: normalizedAddress.PostalCode);
                        if (cost.HasValue)
                        {
                            matchedOption = opt;
                            matchedStoreCost = cost.Value;
                            break;
                        }
                    }

                    if (matchedOption == null && !isSameDestination)
                    {
                        result.AddErrorMessage("We cannot ship this subscription to the selected country or region.");
                        return result;
                    }

                    if (matchedOption != null)
                    {
                        resolvedWarehouseId = matchedOption.WarehouseId;
                        resolvedOptionId = matchedOption.Id;
                        resolvedServiceName = matchedOption.Name;
                        newFlatRate = matchedOption;
                    }

                    if (terms == null && matchedStoreCost.HasValue)
                    {
                        if (string.Equals(existing.CurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
                        {
                            recalculatedShippingCost = currencyService.Round(matchedStoreCost.Value, existing.CurrencyCode);
                        }
                        else
                        {
                            var storeToSub = await exchangeRateCache.GetRateAsync(storeCurrency, existing.CurrencyCode, ct);
                            if (storeToSub is not > 0m)
                            {
                                result.AddErrorMessage("Unable to recalculate shipping cost in the subscription currency right now. Please try again shortly.");
                                return result;
                            }

                            recalculatedShippingCost = currencyService.Round(matchedStoreCost.Value * storeToSub.Value, existing.CurrencyCode);
                        }
                    }
                }
                else if (servableOptions.Count > 0)
                {
                    // Dynamic-only servable options: select a servable warehouse and clear stale flat-rate metadata
                    var matchedDynamic = servableOptions
                        .OrderByDescending(o => o.WarehouseId == savedWarehouseId)
                        .First();
                    resolvedWarehouseId = matchedDynamic.WarehouseId;
                    resolvedOptionId = null;
                    resolvedServiceName = matchedDynamic.Name;
                    resolvedProviderKey = matchedDynamic.ProviderKey;
                    recalculatedShippingCost = null;
                    clearStaleFlatRateMetadata = true;
                }
            }

            var shippingDetails = CreateShippingDetails(
                savedProviderKey, resolvedWarehouseId, resolvedOptionId, resolvedProviderKey, resolvedServiceName, clearStaleFlatRateMetadata);
            if (terms != null)
            {
                var requote = await RequoteShippingAsync(new RequoteRenewalShippingParameters
                {
                    Subscription = existing,
                    Current = terms,
                    CurrentOption = keepsCarrier ? null : soldOption,
                    CurrentAddress = priorShippingAddress,
                    NewOption = isSameDestination ? null : newFlatRate,
                    NewAddress = normalizedAddress,
                    NewQuantity = existing.Quantity,
                    NewProductTaxRate = newProductTaxRate,
                    NewUnitAmount = repricedManualAmount
                }, ct);
                if (requote.Terms == null)
                {
                    result.AddErrorMessage(requote.Error ?? "We cannot ship this subscription to the selected country or region.");
                    return result;
                }

                var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
                var provider = registered?.Provider as ISubscriptionPaymentProvider;
                if (provider == null && !IsManualProvider(existing.PaymentProviderAlias) && requote.Terms.Amount != terms.Amount)
                {
                    result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' is unavailable or does not support subscription updates.");
                    return result;
                }

                // A provider that cannot change the amount refuses it below, so there is nothing to agree to
                if (provider?.SubscriptionCapabilities.SupportsRenewalShipping != false &&
                    AsksForConfirmation(
                        result, existing, repricedManualAmount ?? existing.Amount, requote.Terms.Amount, confirmedRenewalTotal))
                {
                    return result;
                }

                var change = await ChangeRenewalAsync(
                    existing,
                    provider,
                    new RenewalChange(
                        existing.Quantity,
                        repricedManualAmount ?? existing.Amount,
                        provider == null ? requote.Terms with { IsBilledAsOneAmount = terms.IsBilledAsOneAmount } : requote.Terms,
                        normalizedAddress,
                        shippingDetails),
                    sub => ApplyNewTax(sub, repricedManualAmount, updatedTaxIncludedFlag, storeCurrency),
                    "Subscription shipping address updated",
                    $"Subscription shipping address updated ({normalizedAddress.TownCity}, {normalizedAddress.CountryCode}).",
                    auditData: null,
                    ct);
                result.ResultObject = change.ResultObject;
                result.Messages = change.Messages;
                return result;
            }

            if (canAskForOldTerms &&
                IsManualProvider(existing.PaymentProviderAlias) &&
                AsksForConfirmation(
                    result,
                    existing,
                    repricedManualAmount ?? existing.Amount,
                    recalculatedShippingCost ?? existing.GetRenewalShippingAmount() ?? 0m,
                    confirmedRenewalTotal))
            {
                return result;
            }

            Subscription? updated = null;
            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                updated = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var sub = await db.Subscriptions
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .Include(s => s.Customer)
                        .Include(s => s.SellingPlan)
                        .Include(s => s.Product)
                            .ThenInclude(p => p!.ProductRoot)
                        .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
                    if (sub == null) return null;

                    sub.ShippingAddress = normalizedAddress;
                    ApplyNewTax(sub, repricedManualAmount, updatedTaxIncludedFlag, storeCurrency);
                    ApplyShippingDetails(sub, shippingDetails);
                    if (recalculatedShippingCost.HasValue)
                    {
                        sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingCost] = recalculatedShippingCost.Value;
                    }

                    sub.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                    return sub;
                });
                writeScope.Complete();
            }

            if (updated == null)
            {
                result.AddErrorMessage("Subscription not found.");
                return result;
            }

            await LogSubscriptionAuditAsync(
                updated,
                "Subscription shipping address updated",
                $"Subscription shipping address updated ({normalizedAddress.TownCity}, {normalizedAddress.CountryCode}).");

            result.ResultObject = updated;
            return result;
        }
        finally
        {
            opLock.Release();
        }
    }

    /// <summary>
    /// Whether renewals would cost more than now and the customer has not agreed to exactly that total yet. The result then
    /// says so.
    /// </summary>
    private bool AsksForConfirmation(
        SubscriptionRenewalChangeResult result,
        Subscription existing,
        decimal newUnitAmount,
        decimal newShippingAmount,
        decimal? confirmedRenewalTotal)
    {
        var oldTotal = currencyService.Round(existing.GetRenewalTotal(), existing.CurrencyCode);
        var newTotal = currencyService.Round((newUnitAmount * Math.Max(1, existing.Quantity)) + newShippingAmount, existing.CurrencyCode);
        if (newTotal <= oldTotal || confirmedRenewalTotal == newTotal)
        {
            return false;
        }

        RequireConfirmation(result, oldTotal, newTotal, existing.CurrencyCode);
        return true;
    }

    /// <summary>
    /// Whether the caller agreed to another total than the new quantity costs. The result then says what it costs. A caller
    /// that names no total asked for the quantity and gets it.
    /// </summary>
    private bool IsOtherTotal(
        SubscriptionRenewalChangeResult result,
        Subscription existing,
        int newQuantity,
        decimal newShippingAmount,
        decimal? confirmedRenewalTotal)
    {
        var newTotal = currencyService.Round((existing.Amount * newQuantity) + newShippingAmount, existing.CurrencyCode);
        if (confirmedRenewalTotal == null || confirmedRenewalTotal == newTotal)
        {
            return false;
        }

        RequireConfirmation(
            result, currencyService.Round(existing.GetRenewalTotal(), existing.CurrencyCode), newTotal, existing.CurrencyCode);
        return true;
    }

    private void RequireConfirmation(SubscriptionRenewalChangeResult result, decimal oldTotal, decimal newTotal, string currencyCode)
    {
        var confirmation = new SubscriptionRenewalPriceChangeDto
        {
            CurrentRenewalTotal = oldTotal,
            FormattedCurrentRenewalTotal = currencyService.FormatAmount(oldTotal, currencyCode),
            NewRenewalTotal = newTotal,
            FormattedNewRenewalTotal = currencyService.FormatAmount(newTotal, currencyCode),
            CurrencyCode = currencyCode
        };
        confirmation.Error =
            $"With this change each renewal costs {confirmation.FormattedNewRenewalTotal} instead of {confirmation.FormattedCurrentRenewalTotal}. Nothing has been changed. Please agree to the new total first.";
        result.RequiredConfirmation = confirmation;
        result.AddErrorMessage(confirmation.Error);
    }

    /// <summary>
    /// Whether the subscription was sold at a tax inclusive price. One from before this was recorded has it on the order
    /// line it started from.
    /// </summary>
    private static async Task<bool?> LoadPricesIncludeTaxAsync(MerchelloDbContext db, Subscription subscription, CancellationToken ct)
    {
        if (subscription.GetOwnPricesIncludeTax() is { } own)
        {
            return own;
        }

        var lineId = GetExtendedGuid(subscription, Constants.ExtendedDataKeys.SubscriptionInitialLineItemId);
        if (lineId == Guid.Empty)
        {
            return null;
        }

        var initial = await (
            from li in db.LineItems.AsNoTracking()
            join o in db.Orders.AsNoTracking() on li.OrderId equals o.Id
            join i in db.Invoices.AsNoTracking() on o.InvoiceId equals i.Id
            where li.Id == lineId
            select new { Line = li, i.PricesIncludeTax })
            .FirstOrDefaultAsync(ct);
        return initial?.Line.GetPricesIncludeTax(initial.PricesIncludeTax);
    }

    private void ApplyNewTax(Subscription sub, decimal? newAmount, bool? isTaxIncluded, string storeCurrency)
    {
        if (newAmount.HasValue)
        {
            if (string.Equals(sub.CurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
            {
                sub.AmountInStoreCurrency = newAmount.Value;
            }
            else if (sub.AmountInStoreCurrency.HasValue && sub.Amount > 0m)
            {
                sub.AmountInStoreCurrency = currencyService.Round(sub.AmountInStoreCurrency.Value * newAmount.Value / sub.Amount, storeCurrency);
            }

            sub.Amount = newAmount.Value;
        }

        if (isTaxIncluded == true)
        {
            sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal] = true;
        }
        else if (isTaxIncluded == false)
        {
            sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal);
        }
    }

    /// <summary>
    /// The delivery details to save with a new address. A null value removes the detail.
    /// </summary>
    private static Dictionary<string, string?> CreateShippingDetails(
        string? savedProviderKey,
        Guid? warehouseId,
        Guid? shippingOptionId,
        string? providerKey,
        string? serviceName,
        bool clearFlatRate)
    {
        var details = new Dictionary<string, string?>();
        if (warehouseId.HasValue && warehouseId.Value != Guid.Empty)
        {
            details[Constants.ExtendedDataKeys.SubscriptionWarehouseId] = warehouseId.Value.ToString();
        }

        if (clearFlatRate)
        {
            details[Constants.ExtendedDataKeys.SubscriptionShippingOptionId] = null;
            details[Constants.ExtendedDataKeys.SubscriptionShippingCost] = null;
            details[Constants.ExtendedDataKeys.SubscriptionShippingServiceCode] = null;
            if (!string.IsNullOrWhiteSpace(providerKey))
            {
                details[Constants.ExtendedDataKeys.SubscriptionShippingProviderKey] = providerKey;
            }
        }
        else if (shippingOptionId.HasValue && shippingOptionId.Value != Guid.Empty)
        {
            details[Constants.ExtendedDataKeys.SubscriptionShippingOptionId] = shippingOptionId.Value.ToString();
        }

        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            details[Constants.ExtendedDataKeys.SubscriptionShippingServiceName] = serviceName;
        }

        // Clear local-pickup provider metadata if migrating to a parcel shipping address
        if (string.Equals(
                details.GetValueOrDefault(Constants.ExtendedDataKeys.SubscriptionShippingProviderKey) ?? savedProviderKey,
                "local-pickup",
                StringComparison.OrdinalIgnoreCase))
        {
            details[Constants.ExtendedDataKeys.SubscriptionShippingProviderKey] =
                !string.IsNullOrWhiteSpace(providerKey) ? providerKey : "flat-rate";
            details[Constants.ExtendedDataKeys.SubscriptionShippingServiceCode] = null;
        }

        return details;
    }

    public async Task<CrudResult<Subscription>> SkipNextDeliveryAsync(
        Guid subscriptionId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var opLock = GetSubscriptionLock(subscriptionId);
        await opLock.WaitAsync(ct);
        try
        {
            var existing = await GetByIdAsync(subscriptionId, ct);
            if (existing == null)
            {
                result.AddErrorMessage("Subscription not found.");
                return result;
            }

            if (existing.Status != SubscriptionStatus.Active || existing.IsPaused)
            {
                result.AddErrorMessage($"Only active subscriptions can skip the next delivery (current status: {existing.Status}).");
                return result;
            }

            if (existing.CancelAtPeriodEnd)
            {
                result.AddErrorMessage("Cannot skip a delivery on a subscription scheduled for cancellation.");
                return result;
            }

            var now = DateTime.UtcNow;
            if (existing.NextDeliverySkippedUntilUtc.HasValue && existing.NextDeliverySkippedUntilUtc.Value > now)
            {
                result.AddErrorMessage("The next delivery for this subscription has already been skipped.");
                return result;
            }

            var baseNext = existing.NextBillingDate ?? existing.CurrentPeriodEnd ?? now;
            if (baseNext < now)
            {
                baseNext = now;
            }

            var targetNextBillingDate = SubscriptionFactory.ComputeNextPeriodDate(
                baseNext,
                existing.BillingInterval,
                existing.BillingIntervalCount);

            var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            var gatewayMutated = false;
            var effectiveNextBilling = targetNextBillingDate;
            var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
            if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
            {
                if (!subProvider.SubscriptionCapabilities.SupportsSkipNextBilling)
                {
                    result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support skipping the next delivery.");
                    return result;
                }

                var providerRes = await subProvider.SkipNextBillingAsync(existing.ProviderSubscriptionId, targetNextBillingDate, ct);
                if (!providerRes.Success)
                {
                    result.AddErrorMessage(providerRes.ErrorMessage ?? "Payment provider failed to skip the next delivery.");
                    return result;
                }

                if (providerRes.NextBillingDateUtc.HasValue)
                {
                    effectiveNextBilling = providerRes.NextBillingDateUtc.Value;
                }

                gatewayMutated = true;
            }
            else if (!IsManualProvider(existing.PaymentProviderAlias))
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' is unavailable or does not support skipping deliveries.");
                return result;
            }

            var persistCt = gatewayMutated ? CancellationToken.None : ct;
            Subscription? updated = null;
            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                updated = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var sub = await db.Subscriptions
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .Include(s => s.Customer)
                        .Include(s => s.SellingPlan)
                        .Include(s => s.Product)
                            .ThenInclude(p => p!.ProductRoot)
                        .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                    if (sub == null) return null;

                    sub.NextBillingDate = effectiveNextBilling;
                    sub.CurrentPeriodEnd = effectiveNextBilling;
                    sub.SkippedBillingCyclesCount += 1;
                    sub.NextDeliverySkippedUntilUtc = effectiveNextBilling;
                    sub.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(persistCt);
                    return sub;
                });
                writeScope.Complete();
            }

            if (updated == null)
            {
                result.AddErrorMessage("Subscription not found.");
                return result;
            }

            await LogSubscriptionAuditAsync(
                updated,
                "Subscription next delivery skipped",
                $"Next delivery skipped until {effectiveNextBilling:O} (total skipped: {updated.SkippedBillingCyclesCount}).");

            result.ResultObject = updated;
            return result;
        }
        finally
        {
            opLock.Release();
        }
    }

    public async Task<CrudResult<Subscription>> UpdatePaymentMethodAsync(
        Guid subscriptionId,
        Guid savedPaymentMethodId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        if (subscriptionId == Guid.Empty || savedPaymentMethodId == Guid.Empty)
        {
            result.AddErrorMessage("Subscription ID and SavedPaymentMethodId are required.");
            return result;
        }

        var opLock = GetSubscriptionLock(subscriptionId);
        await opLock.WaitAsync(ct);
        try
        {
            Subscription? existing;
            SavedPaymentMethod? savedMethod;
            Guid? defaultStoreId;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                var data = await readScope.ExecuteWithContextAsync(async db =>
                {
                    var sub = await db.Subscriptions
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
                    var method = await db.SavedPaymentMethods
                        .AsNoTracking()
                        .FirstOrDefaultAsync(m => m.Id == savedPaymentMethodId, ct);
                    var defStoreId = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => (Guid?)s.Id)
                        .FirstOrDefaultAsync(ct);
                    return (Sub: sub, Method: method, DefaultStoreId: defStoreId);
                });
                readScope.Complete();
                existing = data.Sub;
                savedMethod = data.Method;
                defaultStoreId = data.DefaultStoreId;
            }

            if (existing == null)
            {
                result.AddErrorMessage("Subscription not found.");
                return result;
            }

            if (existing.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended)
            {
                result.AddErrorMessage($"Cannot change payment method on a subscription in {existing.Status} status.");
                return result;
            }

            if (savedMethod == null || savedMethod.CustomerId != existing.CustomerId)
            {
                result.AddErrorMessage("Saved payment method not found for this customer.");
                return result;
            }

            if (!string.Equals(savedMethod.ProviderAlias, existing.PaymentProviderAlias, StringComparison.OrdinalIgnoreCase))
            {
                result.AddErrorMessage($"The selected payment method must belong to payment provider '{existing.PaymentProviderAlias}'.");
                return result;
            }

            if (!string.IsNullOrWhiteSpace(existing.ProviderCustomerId) &&
                !string.IsNullOrWhiteSpace(savedMethod.ProviderCustomerId) &&
                !string.Equals(existing.ProviderCustomerId, savedMethod.ProviderCustomerId, StringComparison.Ordinal))
            {
                result.AddErrorMessage("The selected payment method belongs to a different provider customer account.");
                return result;
            }

            if (IsSavedMethodExpired(savedMethod.ExpiryMonth, savedMethod.ExpiryYear))
            {
                result.AddErrorMessage("The selected payment method has expired.");
                return result;
            }

            if (string.IsNullOrWhiteSpace(savedMethod.ProviderMethodId))
            {
                result.AddErrorMessage("The selected saved payment method is missing a provider token.");
                return result;
            }

            var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            var gatewayMutated = false;
            var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);

            // A card belongs to the account whose credentials saved it. A store without credentials of its own uses the
            // global account, so its cards have no store.
            var isUsable = registered?.Setting != null
                ? SavedPaymentMethodService.BelongsToAccount(savedMethod, registered.Setting.CredentialsStoreId)
                : (savedMethod.StoreId ?? defaultStoreId) == (existing.StoreId ?? defaultStoreId);
            if (!isUsable)
            {
                result.AddErrorMessage("Saved payment method belongs to a different store.");
                return result;
            }

            if (registered?.Provider is ISubscriptionPaymentProvider subProvider)
            {
                if (!subProvider.SubscriptionCapabilities.SupportsPaymentMethodChange)
                {
                    result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support switching payment methods in-app.");
                    return result;
                }

                var providerRes = await subProvider.UpdateSubscriptionPaymentMethodAsync(
                    existing.ProviderSubscriptionId,
                    savedMethod.ProviderMethodId,
                    ct);
                if (!providerRes.Success)
                {
                    result.AddErrorMessage(providerRes.ErrorMessage ?? "Payment provider failed to update subscription payment method.");
                    return result;
                }

                gatewayMutated = true;
            }
            else if (!IsManualProvider(existing.PaymentProviderAlias))
            {
                result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' is unavailable or does not support switching payment methods.");
                return result;
            }

            var persistCt = gatewayMutated ? CancellationToken.None : ct;
            Subscription? updated = null;
            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                updated = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var sub = await db.Subscriptions
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .Include(s => s.Customer)
                        .Include(s => s.SellingPlan)
                        .Include(s => s.Product)
                            .ThenInclude(p => p!.ProductRoot)
                        .FirstOrDefaultAsync(s => s.Id == subscriptionId, persistCt);
                    if (sub == null) return null;

                    sub.SavedPaymentMethodId = savedMethod.Id;
                    if (string.IsNullOrWhiteSpace(sub.ProviderCustomerId) && !string.IsNullOrWhiteSpace(savedMethod.ProviderCustomerId))
                    {
                        sub.ProviderCustomerId = savedMethod.ProviderCustomerId;
                    }

                    sub.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(persistCt);
                    return sub;
                });
                writeScope.Complete();
            }

            if (updated == null)
            {
                result.AddErrorMessage("Subscription not found.");
                return result;
            }

            await LogSubscriptionAuditAsync(
                updated,
                "Subscription payment method updated",
                $"Subscription payment method switched to {savedMethod.DisplayLabel}.");

            result.ResultObject = updated;
            return result;
        }
        finally
        {
            opLock.Release();
        }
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

        // Pre-resolve subscription metadata (store-scoped), original customer address, product, warehouse, shipping, and tax rate outside write scope
        Guid? preloadedStoreId = null;
        string? preloadedStoreKey = null;
        bool preloadedIsDefaultStore = false;
        bool preloadedIsMultiStoreActive = false;
        Guid? preloadedTaxGroupId = null;
        string? preloadedSku = null;
        decimal preloadedCost = 0m;
        decimal preloadedTaxRate = 0m;
        bool preloadedTaxExempt = false;
        bool preloadedIsDigital = false;
        bool preloadedIsBundle = false;
        Guid preloadedProductId = Guid.Empty;
        string? subCurrencyCheck = null;
        Address? preloadedBillingAddress = null;
        Address? preloadedShippingAddress = null;
        Dictionary<string, object>? preloadedPreviousOrderData = null;
        string? preloadedCustomerName = null;
        Guid preloadedWarehouseId = Guid.Empty;
        Guid preloadedShippingOptionId = Guid.Empty;
        string? preloadedShippingProviderKey = null;
        string? preloadedShippingServiceCode = null;
        string? preloadedShippingServiceName = null;
        decimal? preloadedSavedShippingCostInSubCurrency = null;
        decimal? preloadedTotalWeightKg = null;
        SubscriptionPaidTerms paid;
        Subscription? skipped = null;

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
                            .ThenInclude(pr => pr!.ProductRootWarehouses)
                    .FirstOrDefaultAsync(
                        s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                        ct);
                if (subRow == null) return null;

                if (SubscriptionPaidTerms.IsForSkippedDelivery(subRow, data))
                {
                    skipped = subRow;
                    return null;
                }

                // The renewal is made from what was paid for, which can be a change the buyer just approved or the terms
                // from before a change. The address and the delivery option below follow from it.
                if (!data.IsBetweenPeriods)
                {
                    TryApplyPendingChange(subRow, data, data.Amount, out _);
                }

                var paidTerms = SubscriptionPaidTerms.Find(subRow, data, currencyService, DateTime.UtcNow);
                subRow.UseRenewalTerms(paidTerms.Terms);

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

                // Prefer billing/shipping addresses and shipping/warehouse configuration from the subscription's latest invoice
                var priorInvoice = await (
                    from si in db.SubscriptionInvoices.AsNoTracking()
                    join i in db.Invoices.AsNoTracking() on si.InvoiceId equals i.Id
                    where si.SubscriptionId == subRow.Id
                    orderby si.DateCreated descending
                    select new { i.Id, i.BillingAddress, i.ShippingAddress, i.ExtendedData })
                    .FirstOrDefaultAsync(ct);

                Guid priorOrderWarehouseId = Guid.Empty;
                Guid priorOrderShippingOptionId = Guid.Empty;
                string? priorOrderShippingProviderKey = null;
                string? priorOrderShippingServiceCode = null;
                string? priorOrderShippingServiceName = null;

                if (priorInvoice != null)
                {
                    var priorOrders = await db.Orders
                        .AsNoTracking()
                        .Include(o => o.LineItems)
                        .Where(o => o.InvoiceId == priorInvoice.Id)
                        .ToListAsync(ct);
                    var matchingOrder = priorOrders.FirstOrDefault(o => o.LineItems?.Any(li => li.ProductId == subRow.ProductId) == true)
                        ?? priorOrders.FirstOrDefault();
                    if (matchingOrder != null)
                    {
                        priorOrderWarehouseId = matchingOrder.WarehouseId;
                        priorOrderShippingOptionId = matchingOrder.ShippingOptionId;
                        priorOrderShippingProviderKey = matchingOrder.ShippingProviderKey;
                        priorOrderShippingServiceCode = matchingOrder.ShippingServiceCode;
                        priorOrderShippingServiceName = matchingOrder.ShippingServiceName;
                    }
                }

                var storeAllowedWarehouseIds = resolvedStoreId.HasValue
                    ? await db.MerchelloStoreWarehouses
                        .AsNoTracking()
                        .Where(sw => sw.StoreId == resolvedStoreId.Value)
                        .OrderBy(sw => sw.SortOrder)
                        .Select(sw => sw.WarehouseId)
                        .ToListAsync(ct)
                    : [];

                var savedWarehouseId = GetExtendedGuid(subRow, Constants.ExtendedDataKeys.SubscriptionWarehouseId);
                var candidateWarehouseId = savedWarehouseId != Guid.Empty ? savedWarehouseId : priorOrderWarehouseId;

                var whId = Guid.Empty;
                if (candidateWarehouseId != Guid.Empty)
                {
                    var candidateExists = await db.Warehouses.AsNoTracking().AnyAsync(w => w.Id == candidateWarehouseId, ct);
                    if (candidateExists && (storeAllowedWarehouseIds.Count == 0 || storeAllowedWarehouseIds.Contains(candidateWarehouseId)))
                    {
                        whId = candidateWarehouseId;
                    }
                }

                if (whId == Guid.Empty && subRow.Product?.ProductRoot?.ProductRootWarehouses is { Count: > 0 } productWarehouses)
                {
                    var orderedProductWarehouses = productWarehouses
                        .OrderBy(prw => prw.PriorityOrder)
                        .Select(prw => prw.WarehouseId)
                        .ToList();
                    whId = storeAllowedWarehouseIds.Count > 0
                        ? orderedProductWarehouses.FirstOrDefault(id => storeAllowedWarehouseIds.Contains(id))
                        : orderedProductWarehouses.FirstOrDefault();
                }

                if (whId == Guid.Empty && storeAllowedWarehouseIds.Count > 0)
                {
                    whId = storeAllowedWarehouseIds[0];
                }

                if (whId == Guid.Empty)
                {
                    whId = await db.Warehouses.AsNoTracking().Select(w => w.Id).FirstOrDefaultAsync(ct);
                }

                var savedShippingOptionId = GetExtendedGuid(subRow, Constants.ExtendedDataKeys.SubscriptionShippingOptionId);
                var effectiveShippingOptionId = savedShippingOptionId != Guid.Empty ? savedShippingOptionId : priorOrderShippingOptionId;
                var effectiveShippingProviderKey = GetExtendedString(subRow, Constants.ExtendedDataKeys.SubscriptionShippingProviderKey) ?? priorOrderShippingProviderKey;
                var effectiveShippingServiceCode = GetExtendedString(subRow, Constants.ExtendedDataKeys.SubscriptionShippingServiceCode) ?? priorOrderShippingServiceCode;
                var effectiveShippingServiceName = GetExtendedString(subRow, Constants.ExtendedDataKeys.SubscriptionShippingServiceName) ?? priorOrderShippingServiceName;

                var effectivePackages = subRow.Product?.PackageConfigurations is { Count: > 0 } variantPackages
                    ? variantPackages
                    : subRow.Product?.ProductRoot?.DefaultPackageConfigurations;
                var unitWeightKg = effectivePackages?.Sum(p => Math.Max(0m, p.Weight)) ?? 0m;
                decimal? totalWeightKg = unitWeightKg > 0m ? unitWeightKg * paidTerms.Terms.Quantity : null;

                var custName = string.Join(" ", new[] { subRow.Customer?.FirstName, subRow.Customer?.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
                return new
                {
                    StoreId = resolvedStoreId,
                    StoreKey = storeKey,
                    IsDefaultStore = isDefaultStore,
                    IsMultiStoreActive = isMultiStoreActive,
                    subRow.CurrencyCode,
                    // The exemption of an account is not for somebody who only typed its address
                    TaxExempt = subRow.Customer is { TaxExempt: true } &&
                                (priorInvoice == null ||
                                 !OrderPlacedWithoutAccount.IsMarked(priorInvoice.ExtendedData) ||
                                 InvoiceTaxShippingHelper.IsInvoiceTaxExempt(priorInvoice.ExtendedData)),
                    IsDigital = subRow.Product?.ProductRoot?.IsDigitalProduct ?? false,
                    IsBundle = subRow.Product?.IsBundle ?? false,
                    subRow.ProductId,
                    TaxGroupId = subRow.Product?.ProductRoot?.TaxGroupId,
                    Sku = subRow.Product?.Sku,
                    Cost = subRow.Product?.CostOfGoods ?? 0m,
                    WarehouseId = whId,
                    ShippingOptionId = effectiveShippingOptionId,
                    ShippingProviderKey = effectiveShippingProviderKey,
                    ShippingServiceCode = effectiveShippingServiceCode,
                    ShippingServiceName = effectiveShippingServiceName,
                    BillingAddress = priorInvoice?.BillingAddress,
                    ShippingAddress = subRow.ShippingAddress ?? priorInvoice?.ShippingAddress,
                    PreviousOrderData = priorInvoice?.ExtendedData,
                    SavedShippingCost = GetExtendedDecimal(subRow, Constants.ExtendedDataKeys.SubscriptionShippingCost),
                    TotalWeightKg = totalWeightKg,
                    CustomerName = string.IsNullOrWhiteSpace(custName) ? null : custName,
                    PaidTerms = paidTerms
                };
            });
            readScope.Complete();

            if (skipped != null)
            {
                logger.LogInformation(
                    "Bill {ProviderInvoiceId} of nothing for subscription {SubscriptionId} is for a skipped delivery, so no order is made.",
                    data.ProviderInvoiceId,
                    skipped.Id);
                result.ResultObject = skipped;
                return result;
            }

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
            preloadedIsDigital = meta.IsDigital;
            preloadedIsBundle = meta.IsBundle;
            preloadedProductId = meta.ProductId;
            preloadedTaxGroupId = meta.TaxGroupId;
            preloadedSku = meta.Sku;
            preloadedCost = meta.Cost;
            preloadedWarehouseId = meta.WarehouseId;
            preloadedShippingOptionId = meta.ShippingOptionId;
            preloadedShippingProviderKey = meta.ShippingProviderKey;
            preloadedShippingServiceCode = meta.ShippingServiceCode;
            preloadedShippingServiceName = meta.ShippingServiceName;
            preloadedBillingAddress = meta.BillingAddress;
            preloadedShippingAddress = meta.ShippingAddress;
            preloadedPreviousOrderData = meta.PreviousOrderData;
            preloadedSavedShippingCostInSubCurrency = meta.SavedShippingCost;
            preloadedTotalWeightKg = meta.TotalWeightKg;
            preloadedCustomerName = meta.CustomerName;
            paid = meta.PaidTerms;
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

        // Every period sells the bundle as it is at that time, like its stock, so a renewal gets a record of its own
        var digitalParts = preloadedIsBundle
            ? await BundleDigitalParts.LoadAsync(efCoreScopeProvider, [preloadedProductId], ct)
            : [];

        // Recalculate physical renewal shipping cost for the subscription's current shipping address
        decimal? preloadedRenewalShippingStoreCost = null;
        if (!preloadedIsDigital && preloadedShippingAddress != null)
        {
            if (shippingCostResolver != null && preloadedShippingOptionId != Guid.Empty)
            {
                using var shipScope = efCoreScopeProvider.CreateScope();
                var shippingOption = await shipScope.ExecuteWithContextAsync(async db =>
                    await db.ShippingOptions
                        .AsNoTracking()
                        .FirstOrDefaultAsync(so => so.Id == preloadedShippingOptionId && so.IsEnabled, ct));
                shipScope.Complete();

                if (shippingOption != null &&
                    (string.IsNullOrWhiteSpace(shippingOption.ProviderKey) ||
                     string.Equals(shippingOption.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase)))
                {
                    var resolvedShip = shippingCostResolver.GetTotalShippingCost(
                        shippingOption,
                        taxCountry,
                        taxRegion,
                        weightKg: preloadedTotalWeightKg,
                        postalCode: preloadedShippingAddress.PostalCode);
                    if (resolvedShip.HasValue && resolvedShip.Value >= 0m)
                    {
                        preloadedRenewalShippingStoreCost = resolvedShip.Value;
                    }
                }
            }
        }

        decimal? preloadedShippingTaxRate = null;
        var preloadedIsShippingTaxable = false;
        var isShippingTaxFromProvider = false;
        if (!preloadedIsDigital && !preloadedTaxExempt && taxProviderManager != null)
        {
            var shipTaxCfg = await taxProviderManager.GetShippingTaxConfigurationAsync(taxCountry, taxRegion, ct);
            if (shipTaxCfg.Mode == Tax.Providers.Models.ShippingTaxMode.FixedRate && shipTaxCfg.Rate is > 0m)
            {
                preloadedIsShippingTaxable = true;
                preloadedShippingTaxRate = shipTaxCfg.Rate.Value;
            }
            else if (shipTaxCfg.Mode == Tax.Providers.Models.ShippingTaxMode.Proportional)
            {
                preloadedIsShippingTaxable = true;
                preloadedShippingTaxRate = null;
            }
            else if (shipTaxCfg.Mode == Tax.Providers.Models.ShippingTaxMode.ProviderCalculated)
            {
                isShippingTaxFromProvider = true;
            }
        }

        // With cross-border VAT, a price abroad holds the tax of the destination and not the store's own
        var hasForeignTax = runtime?.Merchello.ReplacesHomeTax(taxCountry) == true;

        Subscription? renewedSub = null;
        Invoice? renewalInvoice = null;
        Guid renewalOrderId = Guid.Empty;
        Guid renewalWarehouseId = Guid.Empty;
        int renewalQuantity = 1;
        var duplicate = false;
        PendingSubscriptionRenewalChange? confirmedWithdrawn = null;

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
                                .Include(s => s.Product)
                                .FirstOrDefaultAsync(
                                    s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                                    ct);
                            if (sub == null)
                            {
                                return (Sub: (Subscription?)null, Inv: (Invoice?)null, OrderId: Guid.Empty, WarehouseId: Guid.Empty, Qty: 0, IsDuplicate: false);
                            }

                            // Idempotency guard: skip duplicate provider renewal invoice IDs or transaction IDs
                            if (!string.IsNullOrWhiteSpace(data.ProviderInvoiceId))
                            {
                                var alreadyExists = await db.SubscriptionInvoices.AnyAsync(
                                    si => si.SubscriptionId == sub.Id && si.ProviderInvoiceId == data.ProviderInvoiceId,
                                    ct);
                                if (alreadyExists)
                                {
                                    return (Sub: sub, Inv: (Invoice?)null, OrderId: Guid.Empty, WarehouseId: Guid.Empty, Qty: 0, IsDuplicate: true);
                                }
                            }
                            else if (!string.IsNullOrWhiteSpace(transactionId))
                            {
                                var alreadyRecordedByTx = await (
                                    from si in db.SubscriptionInvoices
                                    join p in db.Payments on si.InvoiceId equals p.InvoiceId
                                    where si.SubscriptionId == sub.Id &&
                                          (p.TransactionId == transactionId || p.WebhookEventId == transactionId)
                                    select si.Id)
                                    .AnyAsync(ct);
                                if (alreadyRecordedByTx)
                                {
                                    return (Sub: sub, Inv: (Invoice?)null, OrderId: Guid.Empty, WarehouseId: Guid.Empty, Qty: 0, IsDuplicate: true);
                                }
                            }

                            var now = DateTime.UtcNow;
                            // Guard against stale CurrentPeriodEnd from long pauses/dunning outages when webhook omits CurrentPeriodStartUtc
                            var periodStart = data.CurrentPeriodStartUtc
                                ?? (sub.CurrentPeriodEnd.HasValue && sub.CurrentPeriodEnd.Value >= now.AddDays(-1)
                                    ? sub.CurrentPeriodEnd.Value
                                    : now);
                            var periodEnd = data.CurrentPeriodEndUtc ?? SubscriptionFactory.ComputeNextPeriodDate(periodStart, sub.BillingInterval, sub.BillingIntervalCount);
                            var currency = string.IsNullOrWhiteSpace(data.CurrencyCode) ? sub.CurrencyCode : data.CurrencyCode.Trim().ToUpperInvariant();
                            confirmedWithdrawn = null;
                            var keepsPendingChange = !paid.StartsPeriod ||
                                !TryApplyPendingChange(sub, data, data.Amount, out confirmedWithdrawn);
                            var effectiveQty = paid.Terms.Quantity;
                            var baseProductTotal = currencyService.Round(paid.Terms.UnitAmount * effectiveQty, currency);
                            var estimatedShippingInCurrency = 0m;
                            if (!preloadedIsDigital)
                            {
                                if (preloadedRenewalShippingStoreCost is > 0m)
                                {
                                    if (string.Equals(currency, storeCurrency, StringComparison.OrdinalIgnoreCase))
                                    {
                                        estimatedShippingInCurrency = currencyService.Round(preloadedRenewalShippingStoreCost.Value, currency);
                                    }
                                    else if (preloadedQuote != null && preloadedQuote.Rate > 0m)
                                    {
                                        estimatedShippingInCurrency = currencyService.Round(preloadedRenewalShippingStoreCost.Value / preloadedQuote.Rate, currency);
                                    }
                                    else
                                    {
                                        estimatedShippingInCurrency = currencyService.Round(preloadedRenewalShippingStoreCost.Value, currency);
                                    }
                                }
                                else if (!preloadedRenewalShippingStoreCost.HasValue && preloadedSavedShippingCostInSubCurrency is > 0m)
                                {
                                    estimatedShippingInCurrency = currencyService.Round(preloadedSavedShippingCostInSubCurrency.Value, currency);
                                }
                            }

                            var taxIncludedInRenewal = pricesIncludeTax || paid.Terms.IsTaxIncluded;
                            var smallestUnit = 1m / (decimal)Math.Pow(10, currencyService.GetDecimalPlaces(currency));
                            var renewalShippingCost = 0m;
                            decimal renewalTotal;
                            decimal renewalTax = 0m;
                            decimal renewalSubTotal;
                            bool applyTaxOnRenewal;
                            var productTaxRate = preloadedTaxRate;
                            var invoicePricesIncludeTax = pricesIncludeTax;
                            var acceptedAmounts = CalculateAcceptedRenewal(
                                paid.Terms,
                                sub.GetOwnPricesIncludeTax(),
                                data.Amount,
                                currency,
                                preloadedIsDigital,
                                preloadedTaxExempt,
                                hasForeignTax,
                                preloadedTaxRate,
                                preloadedIsShippingTaxable,
                                preloadedShippingTaxRate,
                                isShippingTaxFromProvider);

                            if (acceptedAmounts != null)
                            {
                                renewalTotal = acceptedAmounts.Total;
                                renewalSubTotal = acceptedAmounts.SubTotal;
                                renewalTax = acceptedAmounts.Tax;
                                renewalShippingCost = acceptedAmounts.ShippingCost;
                                productTaxRate = acceptedAmounts.ProductTaxRate;
                                applyTaxOnRenewal = productTaxRate > 0m;
                                invoicePricesIncludeTax = acceptedAmounts.PricesIncludeTax;
                            }
                            else if (data.Amount.HasValue)
                            {
                                renewalTotal = currencyService.Round(data.Amount.Value, currency);

                                // Detect gateway-collected product tax on net-priced subscriptions where sub.Amount
                                // is net (taxIncludedInRenewal == false) so gateway tax is never misclassified as shipping.
                                var handledGatewayCollectedTax = false;
                                if (!taxIncludedInRenewal && !preloadedTaxExempt && preloadedTaxRate > 0m && renewalTotal > baseProductTotal)
                                {
                                    var expectedProductTax = currencyService.Round(baseProductTotal * (preloadedTaxRate / 100m), currency);
                                    var expectedProductWithTax = currencyService.Round(baseProductTotal + expectedProductTax, currency);
                                    var gatewayShipTaxRate = preloadedIsShippingTaxable
                                        ? (preloadedShippingTaxRate ?? preloadedTaxRate)
                                        : 0m;
                                    var expectedShipTax = gatewayShipTaxRate > 0m
                                        ? currencyService.Round(estimatedShippingInCurrency * (gatewayShipTaxRate / 100m), currency)
                                        : 0m;
                                    var expectedShipGross = currencyService.Round(estimatedShippingInCurrency + expectedShipTax, currency);
                                    var expectedBasePlusShip = currencyService.Round(baseProductTotal + expectedShipGross, currency);

                                    var matchesProductWithTaxOnly =
                                        Math.Abs(renewalTotal - expectedProductWithTax) <= smallestUnit &&
                                        (estimatedShippingInCurrency <= 0m || Math.Abs(renewalTotal - expectedBasePlusShip) > smallestUnit);
                                    var matchesProductWithTaxAndShipping =
                                        estimatedShippingInCurrency > 0m &&
                                        renewalTotal >= currencyService.Round(expectedProductWithTax + estimatedShippingInCurrency, currency) - smallestUnit;

                                    if (matchesProductWithTaxOnly)
                                    {
                                        renewalShippingCost = 0m;
                                        renewalSubTotal = baseProductTotal;
                                        renewalTax = Math.Max(0m, currencyService.Round(renewalTotal - baseProductTotal, currency));
                                        applyTaxOnRenewal = true;
                                        handledGatewayCollectedTax = true;
                                    }
                                    else if (matchesProductWithTaxAndShipping)
                                    {
                                        var shippingExcess = Math.Max(0m, currencyService.Round(renewalTotal - expectedProductWithTax, currency));
                                        decimal shippingTax = 0m;
                                        decimal grossShippingPortion;
                                        if (gatewayShipTaxRate > 0m)
                                        {
                                            grossShippingPortion = Math.Min(expectedShipGross, shippingExcess);
                                            renewalShippingCost = currencyService.Round(grossShippingPortion / (1m + (gatewayShipTaxRate / 100m)), currency);
                                            shippingTax = Math.Max(0m, currencyService.Round(grossShippingPortion - renewalShippingCost, currency));
                                        }
                                        else
                                        {
                                            renewalShippingCost = Math.Min(estimatedShippingInCurrency, shippingExcess);
                                            grossShippingPortion = renewalShippingCost;
                                        }

                                        var productGrossPortion = Math.Max(0m, currencyService.Round(renewalTotal - grossShippingPortion, currency));
                                        var net = currencyService.Round(productGrossPortion / (1m + (preloadedTaxRate / 100m)), currency);
                                        var productTax = Math.Max(0m, currencyService.Round(productGrossPortion - net, currency));
                                        renewalSubTotal = net;
                                        renewalTax = currencyService.Round(productTax + shippingTax, currency);
                                        applyTaxOnRenewal = true;
                                        handledGatewayCollectedTax = true;
                                    }
                                    else
                                    {
                                        renewalSubTotal = renewalTotal;
                                        applyTaxOnRenewal = false;
                                    }
                                }
                                else
                                {
                                    renewalSubTotal = renewalTotal;
                                    applyTaxOnRenewal = false;
                                }

                                if (!handledGatewayCollectedTax)
                                {
                                    if (!pricesIncludeTax)
                                    {
                                        var willApplyProductTax = taxIncludedInRenewal && !preloadedTaxExempt && preloadedTaxRate > 0m;
                                        var applicableShipTaxRate = preloadedIsShippingTaxable && !preloadedTaxExempt
                                            ? (preloadedShippingTaxRate ?? (willApplyProductTax ? preloadedTaxRate : 0m))
                                            : 0m;

                                        var shippingTax = 0m;
                                        var grossShippingPortion = 0m;
                                        if (estimatedShippingInCurrency > 0m && renewalTotal > baseProductTotal)
                                        {
                                            var excess = currencyService.Round(renewalTotal - baseProductTotal, currency);
                                            if (applicableShipTaxRate > 0m)
                                            {
                                                var estimatedShippingGross = currencyService.Round(
                                                    estimatedShippingInCurrency * (1m + (applicableShipTaxRate / 100m)),
                                                    currency);
                                                grossShippingPortion = Math.Min(estimatedShippingGross, excess);
                                                renewalShippingCost = currencyService.Round(
                                                    grossShippingPortion / (1m + (applicableShipTaxRate / 100m)),
                                                    currency);
                                                shippingTax = Math.Max(0m, currencyService.Round(grossShippingPortion - renewalShippingCost, currency));
                                            }
                                            else
                                            {
                                                renewalShippingCost = Math.Min(estimatedShippingInCurrency, excess);
                                                grossShippingPortion = renewalShippingCost;
                                            }
                                        }

                                        var productGrossPortion = Math.Max(0m, currencyService.Round(renewalTotal - grossShippingPortion, currency));
                                        applyTaxOnRenewal = willApplyProductTax && productGrossPortion > 0m;
                                        if (applyTaxOnRenewal)
                                        {
                                            var net = currencyService.Round(productGrossPortion / (1m + (preloadedTaxRate / 100m)), currency);
                                            var productTax = Math.Max(0m, currencyService.Round(productGrossPortion - net, currency));
                                            renewalSubTotal = net;
                                            renewalTax = currencyService.Round(productTax + shippingTax, currency);
                                        }
                                        else
                                        {
                                            renewalSubTotal = productGrossPortion;
                                            renewalTax = shippingTax;
                                        }
                                    }
                                    else
                                    {
                                        if (estimatedShippingInCurrency > 0m && renewalTotal > baseProductTotal)
                                        {
                                            renewalShippingCost = Math.Min(
                                                estimatedShippingInCurrency,
                                                currencyService.Round(renewalTotal - baseProductTotal, currency));
                                        }

                                        var productGrossPortion = Math.Max(0m, currencyService.Round(renewalTotal - renewalShippingCost, currency));
                                        applyTaxOnRenewal = !preloadedTaxExempt && preloadedTaxRate > 0m && productGrossPortion > 0m;
                                        renewalSubTotal = productGrossPortion;
                                        if (applyTaxOnRenewal)
                                        {
                                            var net = currencyService.Round(productGrossPortion / (1m + (preloadedTaxRate / 100m)), currency);
                                            renewalTax = Math.Max(0m, currencyService.Round(productGrossPortion - net, currency));
                                        }

                                        if (renewalShippingCost > 0m && preloadedIsShippingTaxable && !preloadedTaxExempt)
                                        {
                                            decimal shippingTax;
                                            if (preloadedShippingTaxRate.HasValue)
                                            {
                                                shippingTax = Math.Max(0m, currencyService.Round(
                                                    renewalShippingCost - currencyService.Round(renewalShippingCost / (1m + (preloadedShippingTaxRate.Value / 100m)), currency),
                                                    currency));
                                            }
                                            else if (taxCalculationService != null && applyTaxOnRenewal)
                                            {
                                                shippingTax = taxCalculationService.CalculateProportionalShippingTax(
                                                    renewalShippingCost,
                                                    renewalTax,
                                                    renewalSubTotal,
                                                    currency);
                                            }
                                            else
                                            {
                                                shippingTax = 0m;
                                            }

                                            renewalTax = currencyService.Round(renewalTax + shippingTax, currency);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                renewalShippingCost = estimatedShippingInCurrency;
                                renewalTotal = currencyService.Round(baseProductTotal + renewalShippingCost, currency);
                                var productGrossPortion = Math.Max(0m, currencyService.Round(renewalTotal - renewalShippingCost, currency));
                                applyTaxOnRenewal = taxIncludedInRenewal && !preloadedTaxExempt && preloadedTaxRate > 0m && productGrossPortion > 0m;
                                renewalSubTotal = productGrossPortion;
                                if (applyTaxOnRenewal)
                                {
                                    var net = currencyService.Round(productGrossPortion / (1m + (preloadedTaxRate / 100m)), currency);
                                    renewalTax = Math.Max(0m, currencyService.Round(productGrossPortion - net, currency));
                                    renewalSubTotal = pricesIncludeTax ? productGrossPortion : net;
                                }

                                if (renewalShippingCost > 0m && preloadedIsShippingTaxable && !preloadedTaxExempt)
                                {
                                    decimal shippingTax;
                                    if (preloadedShippingTaxRate.HasValue)
                                    {
                                        shippingTax = pricesIncludeTax
                                            ? Math.Max(0m, currencyService.Round(renewalShippingCost - currencyService.Round(renewalShippingCost / (1m + (preloadedShippingTaxRate.Value / 100m)), currency), currency))
                                            : currencyService.Round(renewalShippingCost * (preloadedShippingTaxRate.Value / 100m), currency);
                                    }
                                    else if (taxCalculationService != null && applyTaxOnRenewal)
                                    {
                                        shippingTax = taxCalculationService.CalculateProportionalShippingTax(
                                            renewalShippingCost,
                                            renewalTax,
                                            renewalSubTotal,
                                            currency);
                                    }
                                    else
                                    {
                                        shippingTax = 0m;
                                    }

                                    if (pricesIncludeTax)
                                    {
                                        renewalTax = currencyService.Round(renewalTax + shippingTax, currency);
                                    }
                                    else if (shippingTax > 0m)
                                    {
                                        renewalTax = currencyService.Round(renewalTax + shippingTax, currency);
                                        renewalTotal = currencyService.Round(renewalTotal + shippingTax, currency);
                                    }
                                }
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
                            OrderPlacedWithoutAccount.CopyMarks(preloadedPreviousOrderData, inv);
                            inv.StoreId = sub.StoreId;
                            inv.StoreCurrencyCode = storeCurrency;
                            inv.PricesIncludeTax = invoicePricesIncludeTax;
                            if (acceptedAmounts != null)
                            {
                                // The store's setting for delivery prices says nothing about this amount
                                inv.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = invoicePricesIncludeTax;
                            }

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

                            // Attach an Order + Product LineItem so fulfilment, inventory, digital delivery, RMA, and product analytics work identically to initial orders
                            Guid createdOrderId = Guid.Empty;
                            var fallbackWarehouseId = preloadedWarehouseId != Guid.Empty
                                ? preloadedWarehouseId
                                : await db.Warehouses.AsNoTracking().Select(w => w.Id).FirstOrDefaultAsync(ct);
                            if (orderFactory != null && fallbackWarehouseId != Guid.Empty)
                            {
                                var renewalOrder = orderFactory.Create(inv.Id, fallbackWarehouseId, preloadedShippingOptionId, renewalShippingCost);
                                renewalOrder.StoreId = inv.StoreId;
                                if (preloadedIsDigital)
                                {
                                    renewalOrder.Status = OrderStatus.Completed;
                                    renewalOrder.CompletedDate = now;
                                    renewalOrder.ShippingProviderKey = preloadedShippingProviderKey ?? "digital";
                                    renewalOrder.ShippingServiceCode = preloadedShippingServiceCode ?? "digital-delivery";
                                    renewalOrder.ShippingServiceName = preloadedShippingServiceName ?? "Digital Delivery";
                                }
                                else
                                {
                                    renewalOrder.Status = OrderStatus.ReadyToFulfill;
                                    renewalOrder.CompletedDate = null;
                                    renewalOrder.ShippingProviderKey = preloadedShippingProviderKey ?? "subscription";
                                    renewalOrder.ShippingServiceCode = preloadedShippingServiceCode ?? "subscription-renewal";
                                    renewalOrder.ShippingServiceName = preloadedShippingServiceName ?? "Subscription Renewal";
                                }

                                var unitAmt = currencyService.Round(renewalSubTotal / effectiveQty, currency);
                                var unitAmtInStoreCurrency = lockedRate.HasValue
                                    ? currencyService.Round(unitAmt * lockedRate.Value, storeCurrency)
                                    : (string.Equals(currency, storeCurrency, StringComparison.OrdinalIgnoreCase) ? unitAmt : (decimal?)null);

                                var renewalLine = LineItemFactory.CreateSubscriptionRenewalLineItem(
                                    orderId: renewalOrder.Id,
                                    productId: sub.ProductId,
                                    name: sub.PlanName,
                                    sku: preloadedSku ?? $"SUB-{sub.Id.ToString("N")[..8].ToUpperInvariant()}",
                                    unitAmount: unitAmt,
                                    cost: lockedRate.HasValue
                                        ? currencyService.Round(preloadedCost / lockedRate.Value, currency)
                                        : preloadedCost,
                                    quantity: effectiveQty,
                                    isTaxable: applyTaxOnRenewal,
                                    taxRate: applyTaxOnRenewal ? productTaxRate : 0m,
                                    taxGroupId: preloadedTaxGroupId,
                                    isDigitalProduct: preloadedIsDigital,
                                    amountInStoreCurrency: unitAmtInStoreCurrency,
                                    costInStoreCurrency: preloadedCost);
                                BundleDigitalParts.Record(renewalLine, digitalParts);

                                renewalOrder.LineItems = [renewalLine];
                                if (paid.HoldReason != null && !preloadedIsDigital)
                                {
                                    HoldUnreserved(renewalOrder, paid.HoldReason);
                                }

                                inv.Orders = [renewalOrder];
                                createdOrderId = renewalOrder.Id;
                            }

                            if (createdOrderId == Guid.Empty)
                            {
                                AddStaffNote(
                                    inv,
                                    "This subscription renewal was paid, but no order was made because there is no warehouse. Add a warehouse, then deliver this renewal by hand.",
                                    now);
                            }

                            // The reason of a hold says it already. A digital order is never held.
                            if (paid.Note != null && (paid.HoldReason == null || preloadedIsDigital))
                            {
                                AddStaffNote(inv, paid.Note, now);
                            }

                            var withdrawn = sub.GetWithdrawnRenewalChanges();
                            if (paid.StartsPeriod &&
                                withdrawn.Find(change => change.ConfirmedAtUtc != null && change.Quantity == effectiveQty) is { } approved)
                            {
                                var reason = approved.IsUnclear
                                    ? "The payment provider gave no clear answer to a change of the quantity or the address, but it was made there."
                                    : "The customer changed the quantity or the address and took that back, but then approved it at the payment provider.";
                                AddStaffNote(
                                    inv,
                                    $"{reason} Renewals are now for that change: {currencyService.FormatAmount(approved.RenewalTotal, sub.CurrencyCode)} for a quantity of {approved.Quantity}. Ask the customer whether that is right.",
                                    now);
                                withdrawn.Remove(approved);
                                sub.SetWithdrawnRenewalChanges(withdrawn);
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
                            if (!string.IsNullOrWhiteSpace(data.ProviderInvoiceId))
                            {
                                inv.ExtendedData["ProviderInvoiceId"] = data.ProviderInvoiceId;
                            }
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

                            sub.DateUpdated = now;
                            if (!paid.StartsPeriod)
                            {
                                await db.SaveChangesAsync(ct);
                                return (Sub: sub, Inv: inv, OrderId: createdOrderId, WarehouseId: fallbackWarehouseId, Qty: effectiveQty, IsDuplicate: false);
                            }

                            // A delivery was skipped after this renewal was billed, so that one is still to be skipped
                            var isFromBeforeSkip = data is { IsRegularRenewal: true, CurrentPeriodStartUtc: { } billedPeriodStart } &&
                                billedPeriodStart < sub.NextDeliverySkippedUntilUtc - TimeSpan.FromDays(1);
                            if (sub.Status is not (SubscriptionStatus.Cancelled or SubscriptionStatus.Ended))
                            {
                                // The provider is still paused after a payment for a bill from before the pause
                                var isStillPaused = sub.Status == SubscriptionStatus.Paused &&
                                    !(sub.ResumeAt <= now) &&
                                    !(data.CurrentPeriodStartUtc > sub.PausedAt);
                                if (!isStillPaused)
                                {
                                    sub.Status = SubscriptionStatus.Active;
                                    sub.IsPaused = false;
                                    sub.PausedAt = null;
                                    sub.ResumeAt = null;
                                }

                                if (!isFromBeforeSkip)
                                {
                                    sub.NextBillingDate = data.NextBillingDateUtc ?? periodEnd;
                                }
                            }
                            var isLateRenewal = sub.GetReplacedRenewalTerms(now).Any(terms =>
                                terms.Quantity == effectiveQty && SubscriptionPaidTerms.IsReplacedSinceBilling(terms, sub, data, now));
                            if (!isFromBeforeSkip)
                            {
                                sub.CurrentPeriodStart = periodStart;
                                sub.CurrentPeriodEnd = periodEnd;
                                sub.NextDeliverySkippedUntilUtc = null;
                            }
                            // A renewal from before a change says nothing about the quantity of the next one
                            if (data.Quantity is > 0 && !sub.IsBilledAsOneAmount() && !isLateRenewal)
                            {
                                sub.Quantity = data.Quantity.Value;
                            }

                            ClearDunningState(sub);
                            if (!keepsPendingChange)
                            {
                                sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionApprovalRedirectUrl);
                                sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionPendingQuantity);
                            }

                            await db.SaveChangesAsync(ct);
                            return (Sub: sub, Inv: inv, OrderId: createdOrderId, WarehouseId: fallbackWarehouseId, Qty: effectiveQty, IsDuplicate: false);
                        });

                        renewedSub = outcome.Sub;
                        renewalInvoice = outcome.Inv;
                        renewalOrderId = outcome.OrderId;
                        renewalWarehouseId = outcome.WarehouseId;
                        renewalQuantity = outcome.Qty;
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

        if (!duplicate && renewalInvoice != null)
        {
            // Post-commit fulfilment & digital delivery run in separate short scopes so they never roll back the paid renewal invoice
            if (preloadedIsDigital)
            {
                if (paid.StartsPeriod)
                {
                    await DeliverRenewalDownloadsAsync(renewalInvoice, renewedSub.Id);
                }
            }
            else if (renewalOrderId != Guid.Empty && renewalWarehouseId != Guid.Empty)
            {
                // An order that staff have to check first is on hold already. Its release reserves the stock.
                var shouldSubmitToFulfilment = paid.HoldReason == null;
                if (shouldSubmitToFulfilment && inventoryService != null)
                {
                    try
                    {
                        var reserveRes = await inventoryService.ReserveStockDetailedAsync(
                            renewedSub.ProductId,
                            renewalWarehouseId,
                            Math.Max(1, renewalQuantity),
                            cancellationToken: CancellationToken.None);

                        if (!reserveRes.Success || reserveRes.ResultObject?.Reserved != true)
                        {
                            // Unreserved renewal (AllowBackorder == false & insufficient stock): place OnHold
                            // rather than AwaitingStock so it never corrupts BackorderPromotionService's FIFO
                            // backorder pool, steals reserved stock from ReadyToFulfill orders, or fires Waitlist emails.
                            shouldSubmitToFulfilment = false;
                            logger.LogWarning(
                                "Insufficient stock reserving renewal order {OrderId} for subscription {SubscriptionId} (product {ProductId}, warehouse {WarehouseId}, qty {Qty}). Marking order OnHold.",
                                renewalOrderId,
                                renewedSub.Id,
                                renewedSub.ProductId,
                                renewalWarehouseId,
                                renewalQuantity);
                            await HoldRenewalOrderAsync(
                                renewalOrderId,
                                "Not enough stock for this subscription renewal. Nothing is reserved for it.");
                        }
                        else if (reserveRes.ResultObject.IsBackordered)
                        {
                            shouldSubmitToFulfilment = false;
                            logger.LogInformation(
                                "Renewal order {OrderId} for subscription {SubscriptionId} (product {ProductId}, warehouse {WarehouseId}, qty {Qty}) reserved into backorder capacity. Marking order AwaitingStock.",
                                renewalOrderId,
                                renewedSub.Id,
                                renewedSub.ProductId,
                                renewalWarehouseId,
                                renewalQuantity);
                            await MarkRenewalOrderBackorderedAsync(renewalOrderId);
                        }
                    }
                    catch (Exception ex)
                    {
                        shouldSubmitToFulfilment = false;
                        logger.LogError(
                            ex,
                            "Error reserving inventory for renewal order {OrderId} of subscription {SubscriptionId}. Marking order OnHold.",
                            renewalOrderId,
                            renewedSub.Id);
                        try
                        {
                            await HoldRenewalOrderAsync(
                                renewalOrderId,
                                "The stock for this subscription renewal could not be checked. Nothing is reserved for it.");
                        }
                        catch (Exception holdEx)
                        {
                            logger.LogError(
                                holdEx,
                                "Failed to mark renewal order {OrderId} OnHold after inventory error.",
                                renewalOrderId);
                        }
                    }
                }

                if (shouldSubmitToFulfilment && fulfilmentSubmissionService != null)
                {
                    try
                    {
                        await fulfilmentSubmissionService.SubmitOrderAsync(
                            new SubmitFulfilmentOrderParameters
                            {
                                OrderId = renewalOrderId,
                                Source = FulfilmentSubmissionSource.PaymentCreated,
                                RequirePaidInvoice = false
                            },
                            CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to submit renewal order {OrderId} for subscription {SubscriptionId} to fulfilment.",
                            renewalOrderId,
                            renewedSub.Id);
                    }
                }
            }

            // After the stock check: an order that it put on hold gets its downloads when the hold ends
            if (preloadedIsBundle && !preloadedIsDigital && paid.StartsPeriod)
            {
                await DeliverRenewalDownloadsAsync(renewalInvoice, renewedSub.Id);
            }

            if (confirmedWithdrawn != null)
            {
                await LogConfirmedWithdrawnAsync(renewedSub, confirmedWithdrawn);
            }

            if (paid.StartsPeriod)
            {
                await PublishSafeAsync(renewedSub, s => new SubscriptionRenewedNotification(s, renewalInvoice));
            }
        }

        result.ResultObject = renewedSub;
        return result;
    }

    private async Task DeliverRenewalDownloadsAsync(Invoice renewalInvoice, Guid subscriptionId)
    {
        if (digitalProductService == null)
        {
            return;
        }

        try
        {
            var linksResult = await digitalProductService.CreateDownloadLinksWithStatusAsync(
                new CreateDownloadLinksParameters { InvoiceId = renewalInvoice.Id },
                CancellationToken.None);
            if (linksResult.Success && linksResult.ResultObject is { CreatedNewLinks: true, Links.Count: > 0 } created)
            {
                await PublishNotificationSafeAsync(
                    new DigitalProductDeliveredNotification(renewalInvoice, created.Links),
                    nameof(DigitalProductDeliveredNotification));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to generate digital download links for renewal invoice {InvoiceId} of subscription {SubscriptionId}.",
                renewalInvoice.Id,
                subscriptionId);
        }
    }

    private static void AddStaffNote(Invoice invoice, string text, DateTime now) =>
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = now,
            Description = text,
            Author = "System",
            VisibleToCustomer = false
        });

    /// <summary>
    /// Splits a renewal into product, delivery and tax with the terms the shopper accepted. Null for a subscription from
    /// before those terms were kept: its split has to be estimated.
    /// </summary>
    private SubscriptionRenewalAmounts? CalculateAcceptedRenewal(
        SubscriptionRenewalTerms paidTerms,
        bool? pricesIncludeTax,
        decimal? chargedAmount,
        string currencyCode,
        bool isDigital,
        bool isTaxExempt,
        bool hasForeignTax,
        decimal productTaxRate,
        bool isShippingTaxable,
        decimal? shippingTaxRate,
        bool isShippingTaxFromProvider)
    {
        var terms = paidTerms.Shipping;
        if (pricesIncludeTax is not { } soldWithTax || (terms == null && !isDigital))
        {
            return null;
        }

        var expectedProduct = Round(paidTerms.UnitAmount * paidTerms.Quantity);
        var expectedShipping = paidTerms.ShippingAmount;
        var total = Round(chargedAmount ?? expectedProduct + expectedShipping);
        var shipping = Math.Min(expectedShipping, Math.Max(0m, total));
        var product = total - shipping;

        var isTaxIncluded = paidTerms.IsTaxIncluded;
        if (isTaxExempt)
        {
            productTaxRate = 0m;
        }
        else if (productTaxRate <= 0m && isTaxIncluded)
        {
            productTaxRate = terms?.ProductTaxRate ?? 0m;
        }

        decimal productTax;
        if (isTaxIncluded || soldWithTax)
        {
            productTax = product - Round(product / (1m + (productTaxRate / 100m)));
        }
        else
        {
            // Sold without tax. The provider may add it by itself, such as with Stripe Tax.
            var addedTax = Round(expectedProduct * (productTaxRate / 100m));
            productTax = product - expectedProduct == addedTax ? addedTax : 0m;
        }

        productTaxRate = productTax > 0m ? productTaxRate : 0m;
        var effectiveShippingTaxRate = isTaxExempt
            ? 0m
            : isShippingTaxFromProvider
                ? terms?.TaxRate ?? 0m
                : isShippingTaxable ? shippingTaxRate ?? productTaxRate : 0m;
        var netShipping = terms is { RawCostIncludesTax: false } &&
                          shipping == terms.Amount &&
                          effectiveShippingTaxRate == terms.TaxRate
            ? Math.Min(terms.RawCost, shipping)
            : Round(shipping / (1m + (effectiveShippingTaxRate / 100m)));
        var shippingTax = shipping - netShipping;

        var showsTaxInclusivePrices = soldWithTax && !isTaxExempt && !hasForeignTax;
        return new SubscriptionRenewalAmounts(
            total,
            showsTaxInclusivePrices ? product : product - productTax,
            productTax + shippingTax,
            showsTaxInclusivePrices ? shipping : netShipping,
            productTaxRate,
            showsTaxInclusivePrices);

        decimal Round(decimal amount) => currencyService.Round(amount, currencyCode);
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
        var effectiveReason = !string.IsNullOrWhiteSpace(reason) ? reason.Trim() : data.FailureReason?.Trim();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Include(s => s.Customer)
                    .Include(s => s.Product)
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

                var now = DateTime.UtcNow;
                sub.Status = data.Status == SubscriptionStatus.Unpaid
                    ? SubscriptionStatus.Unpaid
                    : SubscriptionStatus.PastDue;

                var failures = GetExtendedInt(sub, Constants.ExtendedDataKeys.SubscriptionPaymentFailureCount) + 1;
                sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionPaymentFailureCount] = failures;
                sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionLastPaymentFailedAtUtc] = now.ToString("O", CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(effectiveReason))
                {
                    sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionLastPaymentFailureReason] =
                        effectiveReason.Length <= 500 ? effectiveReason : effectiveReason[..500];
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
            await PublishSafeAsync(updated, s => new SubscriptionPaymentFailedNotification(s, effectiveReason));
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
        var keepsPendingChange = false;
        PendingSubscriptionRenewalChange? confirmedWithdrawn = null;

        // Pre-fetch FX quote outside DB scope only when webhook changes Amount or CurrencyCode
        string? storeCurrency = null;
        ExchangeRates.Models.ExchangeRateQuote? fxQuote = null;
        if (data.Amount.HasValue || !string.IsNullOrWhiteSpace(data.CurrencyCode))
        {
            var runtime = storeSettingsService != null
                ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
                : null;
            storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? "USD";
            if (!string.IsNullOrWhiteSpace(data.CurrencyCode) &&
                !string.Equals(data.CurrencyCode.Trim(), storeCurrency, StringComparison.OrdinalIgnoreCase))
            {
                fxQuote = await exchangeRateCache.GetRateQuoteAsync(data.CurrencyCode.Trim().ToUpperInvariant(), storeCurrency, ct);
            }
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Include(s => s.Customer)
                    .Include(s => s.Product)
                    .FirstOrDefaultAsync(
                        s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                        ct);
                if (sub == null) return null;

                previousStatus = sub.Status;
                previousCancelAtPeriodEnd = sub.CancelAtPeriodEnd;
                if (data.KeepsStatus)
                {
                    effectiveTargetStatus = sub.Status;
                }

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
                // Defense-in-depth: Stripe uses TrialEnd to shift the next billing date during SkipNextDeliveryAsync.
                // Never let a skip-shift webhook demote an Active subscription back to Trialing or overwrite TrialEndsAt.
                var isSkipShiftWebhook =
                    sub.Status == SubscriptionStatus.Active &&
                    sub.NextDeliverySkippedUntilUtc.HasValue &&
                    effectiveTargetStatus == SubscriptionStatus.Trialing &&
                    data.TrialEndsAtUtc.HasValue &&
                    Math.Abs((data.TrialEndsAtUtc.Value.ToUniversalTime() - sub.NextDeliverySkippedUntilUtc.Value.ToUniversalTime()).TotalMinutes) <= 5;
                if (isSkipShiftWebhook)
                {
                    effectiveTargetStatus = SubscriptionStatus.Active;
                }

                sub.Status = effectiveTargetStatus;
                sub.IsPaused = effectiveTargetStatus == SubscriptionStatus.Paused;
                keepsPendingChange = !TryApplyPendingChange(sub, data, renewalAmount: null, out confirmedWithdrawn);
                var replacedTerms = sub.GetRenewalTerms();
                var isBilledAsOneAmount = sub.IsBilledAsOneAmount();

                if (effectiveTargetStatus == SubscriptionStatus.Paused)
                {
                    sub.PausedAt ??= now;
                    if (data.ResumeAtUtc.HasValue)
                    {
                        sub.ResumeAt = data.ResumeAtUtc;
                    }
                }
                else if (effectiveTargetStatus is SubscriptionStatus.Active or SubscriptionStatus.Trialing)
                {
                    sub.PausedAt = null;
                    sub.ResumeAt = null;
                    if (!keepsPendingChange)
                    {
                        sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionApprovalRedirectUrl);
                        sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionPendingQuantity);
                    }

                    if (previousStatus is SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid)
                    {
                        ClearDunningState(sub);
                    }
                }

                if (data.CancelAtPeriodEnd.HasValue)
                {
                    sub.CancelAtPeriodEnd = data.CancelAtPeriodEnd.Value;
                    if (data.CancelAtPeriodEnd.Value)
                    {
                        sub.CancelledAt ??= now;
                        if (!string.IsNullOrWhiteSpace(data.CancellationReason))
                        {
                            sub.CancellationReason = data.CancellationReason;
                        }
                    }
                    else if (effectiveTargetStatus is SubscriptionStatus.Active or SubscriptionStatus.Trialing)
                    {
                        sub.CancelledAt = null;
                    }
                }

                if (data.CurrentPeriodStartUtc.HasValue) sub.CurrentPeriodStart = data.CurrentPeriodStartUtc;
                if (data.CurrentPeriodEndUtc.HasValue) sub.CurrentPeriodEnd = data.CurrentPeriodEndUtc;
                if (data.NextBillingDateUtc.HasValue) sub.NextBillingDate = data.NextBillingDateUtc;
                if (data.TrialEndsAtUtc.HasValue && !isSkipShiftWebhook) sub.TrialEndsAt = data.TrialEndsAtUtc;
                if (data.Quantity.HasValue && data.Quantity.Value > 0 && !isBilledAsOneAmount) sub.Quantity = data.Quantity.Value;
                if (!string.IsNullOrWhiteSpace(data.ProviderPlanId)) sub.ProviderPlanId = data.ProviderPlanId;

                if (!string.IsNullOrWhiteSpace(data.CurrencyCode))
                {
                    sub.CurrencyCode = data.CurrencyCode.Trim().ToUpperInvariant();
                }

                // Without a quantity, the amount can just as well be the price of all items together
                var isUnitAmount = data.Quantity is > 0 || sub.Quantity <= 1;
                if (data.Amount.HasValue && data.Amount.Value > 0m && !isBilledAsOneAmount && isUnitAmount)
                {
                    sub.Amount = currencyService.Round(data.Amount.Value, sub.CurrencyCode);
                    var effectiveStoreCurrency = storeCurrency ?? sub.CurrencyCode;
                    if (string.Equals(sub.CurrencyCode, effectiveStoreCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        sub.AmountInStoreCurrency = sub.Amount;
                    }
                    else if (fxQuote != null && fxQuote.Rate > 0m)
                    {
                        sub.AmountInStoreCurrency = currencyService.Round(sub.Amount * fxQuote.Rate, effectiveStoreCurrency);
                    }
                }

                sub.KeepReplacedRenewalTerms(replacedTerms, now);
                if (effectiveTargetStatus == SubscriptionStatus.Cancelled)
                {
                    sub.CancelledAt ??= now;
                    sub.NextBillingDate = null;
                    if (!string.IsNullOrWhiteSpace(data.CancellationReason)) sub.CancellationReason = data.CancellationReason;
                    ClearWaitingChange(sub);
                }
                else if (effectiveTargetStatus == SubscriptionStatus.Ended)
                {
                    sub.EndedAt ??= now;
                    sub.NextBillingDate = null;
                    ClearWaitingChange(sub);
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

        if (confirmedWithdrawn != null)
        {
            await LogConfirmedWithdrawnAsync(updated, confirmedWithdrawn);
        }

        if (!ignoredTerminal)
        {
            var scheduledCancelTriggered =
                !previousCancelAtPeriodEnd &&
                updated.CancelAtPeriodEnd &&
                effectiveTargetStatus is SubscriptionStatus.Active or SubscriptionStatus.Trialing;
            var resumedOrRecovered =
                effectiveTargetStatus is SubscriptionStatus.Active or SubscriptionStatus.Trialing &&
                (previousStatus is SubscriptionStatus.Paused or SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid ||
                 (previousCancelAtPeriodEnd && !updated.CancelAtPeriodEnd));

            if (effectiveTargetStatus == SubscriptionStatus.Cancelled && previousStatus != SubscriptionStatus.Cancelled)
            {
                await PublishSafeAsync(updated, s => new SubscriptionCancelledNotification(s, updated.CancelAtPeriodEnd, data.CancellationReason));
            }
            else if (scheduledCancelTriggered)
            {
                await PublishSafeAsync(updated, s => new SubscriptionCancelledNotification(s, true, data.CancellationReason));
            }
            else if (effectiveTargetStatus == SubscriptionStatus.Paused && previousStatus != SubscriptionStatus.Paused)
            {
                await PublishSafeAsync(updated, s => new SubscriptionPausedNotification(s));
            }
            else if (resumedOrRecovered)
            {
                await PublishSafeAsync(updated, s => new SubscriptionResumedNotification(s));
            }
            else if (effectiveTargetStatus == SubscriptionStatus.Ended && previousStatus != SubscriptionStatus.Ended)
            {
                await PublishSafeAsync(updated, s => new SubscriptionEndedNotification(s));
            }
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Subscription>> ProcessTrialEndingWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        var alias = paymentProviderAlias.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(data.ProviderSubscriptionId))
        {
            result.AddErrorMessage("ProviderSubscriptionId is required for trial-ending webhook.");
            return result;
        }

        Subscription? updated = null;
        var ignoredTerminal = false;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Include(s => s.Customer)
                    .Include(s => s.Product)
                    .FirstOrDefaultAsync(
                        s => s.PaymentProviderAlias == alias && s.ProviderSubscriptionId == data.ProviderSubscriptionId,
                        ct);
                if (sub == null) return null;

                if (sub.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended)
                {
                    ignoredTerminal = true;
                    return sub;
                }

                // Suppress bogus trial-ending webhooks triggered by Stripe's TrialEnd shift during SkipNextDeliveryAsync
                if (sub.Status != SubscriptionStatus.Trialing &&
                    sub.NextDeliverySkippedUntilUtc.HasValue &&
                    data.TrialEndsAtUtc.HasValue &&
                    Math.Abs((data.TrialEndsAtUtc.Value.ToUniversalTime() - sub.NextDeliverySkippedUntilUtc.Value.ToUniversalTime()).TotalMinutes) <= 5)
                {
                    ignoredTerminal = true;
                    return sub;
                }

                if (data.TrialEndsAtUtc.HasValue)
                {
                    sub.TrialEndsAt = data.TrialEndsAtUtc;
                }

                if (data.NextBillingDateUtc.HasValue)
                {
                    sub.NextBillingDate = data.NextBillingDateUtc;
                }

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
            await PublishSafeAsync(updated, s => new SubscriptionTrialEndingNotification(s));
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<SubscriptionDetailDto>> SyncFromProviderAsync(Guid subscriptionId, CancellationToken ct = default)
    {
        // A quantity that is changed at the same time would make the price of one item wrong
        var opLock = GetSubscriptionLock(subscriptionId);
        await opLock.WaitAsync(ct);
        try
        {
            return await SyncLockedAsync(subscriptionId, ct);
        }
        finally
        {
            opLock.Release();
        }
    }

    private async Task<CrudResult<SubscriptionDetailDto>> SyncLockedAsync(Guid subscriptionId, CancellationToken ct)
    {
        var result = new CrudResult<SubscriptionDetailDto>();
        var existing = await GetByIdAsync(subscriptionId, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Subscription not found.");
            return result;
        }

        var storeScopeTarget = await ResolveStoreScopeMetadataAsync(existing.StoreId, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var registered = await paymentProviderManager.GetProviderAsync(existing.PaymentProviderAlias, requireEnabled: false, ct);
        if (registered?.Provider is not ISubscriptionPaymentProvider subProvider)
        {
            result.AddErrorMessage($"Payment provider '{existing.PaymentProviderAlias}' does not support subscription synchronization.");
            return result;
        }

        var providerRes = await subProvider.GetProviderSubscriptionAsync(existing.ProviderSubscriptionId, ct);
        if (!providerRes.Success)
        {
            result.AddErrorMessage(providerRes.ErrorMessage ?? "Failed to fetch subscription state from payment provider.");
            return result;
        }

        // What the provider charges is what counts, as long as it is the price of a whole number of items
        decimal? billedUnitAmount = null;
        if (providerRes.RenewalTotal is > 0m && !existing.IsBilledAsOneAmount() && GetWaitingChange(existing) == null)
        {
            var quantity = Math.Max(1, existing.Quantity);
            var share = currencyService.Round(providerRes.RenewalTotal.Value / quantity, existing.CurrencyCode);
            billedUnitAmount = share * quantity == providerRes.RenewalTotal ? share : null;
        }

        var unitAmount = billedUnitAmount == existing.Amount ? null : billedUnitAmount;

        var webhookData = new SubscriptionWebhookData
        {
            Amount = unitAmount,
            Quantity = unitAmount.HasValue ? Math.Max(1, existing.Quantity) : null,
            CurrencyCode = unitAmount.HasValue ? existing.CurrencyCode : null,
            ProviderSubscriptionId = existing.ProviderSubscriptionId,
            ProviderCustomerId = providerRes.ProviderCustomerId,
            ProviderPlanId = providerRes.ProviderPlanId,
            Status = providerRes.Status,
            CurrentPeriodStartUtc = providerRes.CurrentPeriodStartUtc,
            CurrentPeriodEndUtc = providerRes.CurrentPeriodEndUtc,
            NextBillingDateUtc = providerRes.NextBillingDateUtc,
            TrialEndsAtUtc = providerRes.TrialEndsAtUtc,
            CancelAtPeriodEnd = providerRes.CancelAtPeriodEnd
        };

        var syncRes = await ProcessStatusWebhookAsync(existing.PaymentProviderAlias, webhookData, providerRes.Status, ct);
        if (!syncRes.Success)
        {
            foreach (var msg in syncRes.Messages)
            {
                result.Messages.Add(msg);
            }
            return result;
        }

        if (billedUnitAmount.HasValue && subProvider.SubscriptionCapabilities.ReportsRenewalTotal)
        {
            await ConfirmRaisedPriceAsync(existing, billedUnitAmount.Value, ct);
        }

        // Preserve any freshly returned approval redirect URL when still awaiting buyer approval
        if (!string.IsNullOrWhiteSpace(providerRes.ApprovalRedirectUrl) &&
            providerRes.Status == SubscriptionStatus.Unpaid)
        {
            using var urlScope = efCoreScopeProvider.CreateScope();
            await urlScope.ExecuteWriteWithContextAsync(async db =>
            {
                var sub = await db.Subscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
                if (sub != null)
                {
                    sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionApprovalRedirectUrl] = providerRes.ApprovalRedirectUrl;
                    sub.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
                return true;
            });
            urlScope.Complete();
        }

        var refreshed = await GetDetailByIdAsync(subscriptionId, ct);
        if (refreshed == null)
        {
            result.AddErrorMessage("Subscription not found after synchronization.");
            return result;
        }

        result.ResultObject = refreshed;
        return result;
    }

    public async Task<int> LinkSavedPaymentMethodForInvoiceAsync(
        Guid invoiceId,
        Guid savedPaymentMethodId,
        string? providerCustomerId = null,
        CancellationToken ct = default)
    {
        if (invoiceId == Guid.Empty || savedPaymentMethodId == Guid.Empty)
        {
            return 0;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var updatedCount = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var subIds = await db.SubscriptionInvoices
                .AsNoTracking()
                .Where(si => si.InvoiceId == invoiceId)
                .Select(si => si.SubscriptionId)
                .Distinct()
                .ToListAsync(ct);
            if (subIds.Count == 0)
            {
                return 0;
            }

            var subs = await db.Subscriptions
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Where(s => subIds.Contains(s.Id))
                .ToListAsync(ct);

            var count = 0;
            var now = DateTime.UtcNow;
            foreach (var sub in subs)
            {
                var changed = false;
                if (!sub.SavedPaymentMethodId.HasValue)
                {
                    sub.SavedPaymentMethodId = savedPaymentMethodId;
                    changed = true;
                }

                if (string.IsNullOrWhiteSpace(sub.ProviderCustomerId) && !string.IsNullOrWhiteSpace(providerCustomerId))
                {
                    sub.ProviderCustomerId = providerCustomerId;
                    changed = true;
                }

                if (changed)
                {
                    sub.DateUpdated = now;
                    count++;
                }
            }

            if (count > 0)
            {
                await db.SaveChangesAsync(ct);
            }

            return count;
        });
        scope.Complete();
        return updatedCount;
    }

    /// <summary>
    /// Holds a paid renewal order that has no stock. The record of what is not reserved keeps a later cancellation from
    /// returning stock that was never taken, and lets a release reserve it.
    /// </summary>
    private Task HoldRenewalOrderAsync(Guid orderId, string reason) =>
        UpdateRenewalOrderAsync(orderId, order => HoldUnreserved(order, reason));

    private static void HoldUnreserved(Order order, string reason)
    {
        OrderHoldState.SetStatus(order, OrderStatus.OnHold, OrderHoldOwner.Staff, new OrderHoldDetails(reason, StaffName: null));
        UnreservedStock.Set(
            order,
            (order.LineItems ?? [])
                .Where(li => li.LineItemType == LineItemType.Product)
                .Select(li => KeyValuePair.Create(li.Id, li.Quantity)));
    }

    private Task MarkRenewalOrderBackorderedAsync(Guid orderId) =>
        UpdateRenewalOrderAsync(orderId, order =>
        {
            order.Status = OrderStatus.AwaitingStock;
            foreach (var li in (order.LineItems ?? []).Where(li => li.LineItemType == LineItemType.Product))
            {
                li.ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
            }
        });

    private async Task UpdateRenewalOrderAsync(Guid orderId, Action<Order> update)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var order = await db.Orders
                .Include(o => o.LineItems)
                .FirstOrDefaultAsync(o => o.Id == orderId, CancellationToken.None);
            if (order != null && order.Status == OrderStatus.ReadyToFulfill)
            {
                update(order);
                order.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
            }
            return true;
        });
        scope.Complete();
    }

    private async Task PublishNotificationSafeAsync<TNotification>(TNotification notification, string notificationName)
        where TNotification : Notifications.Base.MerchelloNotification
    {
        try
        {
            await notificationPublisher.PublishAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error publishing {NotificationName}.", notificationName);
        }
    }

    /// <summary>
    /// Publishes a notification about a subscription, with the buyer of the order that started it as its customer.
    /// </summary>
    private async Task PublishSafeAsync<TNotification>(Subscription subscription, Func<Subscription, TNotification> create)
        where TNotification : Notifications.Base.MerchelloNotification
    {
        Subscription forNotification;
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            forNotification = await scope.ExecuteWithContextAsync(db =>
                SubscriptionBuyer.ForNotificationAsync(db, subscription, CancellationToken.None));
            scope.Complete();
        }
        catch (Exception ex)
        {
            // The email could go to somebody else's address
            logger.LogError(
                ex,
                "{NotificationName} of subscription {SubscriptionId} was not published: the order that started it could not be read.",
                typeof(TNotification).Name,
                subscription.Id);
            return;
        }

        await PublishNotificationSafeAsync(create(forNotification), typeof(TNotification).Name);
    }

    private async Task<Dictionary<string, SubscriptionProviderCapabilitiesDto>> LoadProviderCapabilitiesMapAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, SubscriptionProviderCapabilitiesDto>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var providers = await paymentProviderManager.GetAvailableProvidersAsync(ct);
            foreach (var registered in providers)
            {
                if (registered.Provider is ISubscriptionPaymentProvider subProvider &&
                    !string.IsNullOrWhiteSpace(registered.Metadata.Alias))
                {
                    var caps = subProvider.SubscriptionCapabilities;
                    map[registered.Metadata.Alias] = new SubscriptionProviderCapabilitiesDto
                    {
                        SupportsPause = caps.SupportsPause,
                        SupportsQuantityChange = caps.SupportsQuantityChange,
                        SupportsCustomerPortal = caps.SupportsCustomerPortal,
                        SupportsTrialPeriods = caps.SupportsTrialPeriods,
                        SupportsCancelAtPeriodEnd = caps.SupportsCancelAtPeriodEnd,
                        SupportsSkipNextBilling = caps.SupportsSkipNextBilling,
                        SupportsPaymentMethodChange = caps.SupportsPaymentMethodChange
                    };
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to resolve subscription provider capabilities map; falling back to default DTO values.");
        }

        return map;
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault, bool IsMultiStoreActive)?> ResolveStoreScopeMetadataAsync(
        Guid? storeId,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var meta = await scope.ExecuteWithContextAsync(async db =>
        {
            var isMultiStoreActive = await db.MerchelloStores
                .AsNoTracking()
                .CountAsync(s => s.IsActive, ct) > 1;

            if (storeId.HasValue && storeId.Value != Guid.Empty)
            {
                var storeMeta = await db.MerchelloStores
                    .AsNoTracking()
                    .Where(s => s.Id == storeId.Value)
                    .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                    .FirstOrDefaultAsync(ct);
                return storeMeta == null
                    ? (StoreId: storeId.Value, StoreKey: (string?)null, IsDefault: false, IsMultiStoreActive: true)
                    : (StoreId: storeMeta.Id, StoreKey: (string?)storeMeta.StoreKey, IsDefault: storeMeta.IsDefault, IsMultiStoreActive: isMultiStoreActive || !storeMeta.IsDefault);
            }

            // Legacy default-store rows store StoreId == null; resolve the default store so All-Stores calls pick up default-store provider overrides
            var defaultStore = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => s.IsDefault)
                .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                .FirstOrDefaultAsync(ct);

            return defaultStore == null
                ? ((Guid StoreId, string? StoreKey, bool IsDefault, bool IsMultiStoreActive)?)null
                : (StoreId: defaultStore.Id, StoreKey: (string?)defaultStore.StoreKey, IsDefault: true, IsMultiStoreActive: isMultiStoreActive);
        });
        scope.Complete();

        return meta;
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

    private static void ClearDunningState(Subscription sub)
    {
        sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionPaymentFailureCount);
        sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionLastPaymentFailedAtUtc);
        sub.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionLastPaymentFailureReason);
    }

    private static string? GetExtendedString(Subscription sub, string key)
    {
        if (sub.ExtendedData == null || !sub.ExtendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var str = raw.UnwrapJsonElement()?.ToString();
        return string.IsNullOrWhiteSpace(str) ? null : str.Trim();
    }

    private static Guid GetExtendedGuid(Subscription sub, string key)
    {
        var raw = GetExtendedString(sub, key);
        return !string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out var parsed) ? parsed : Guid.Empty;
    }

    private static int GetExtendedInt(Subscription sub, string key)
    {
        if (sub.ExtendedData == null || !sub.ExtendedData.TryGetValue(key, out var raw))
        {
            return 0;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped switch
        {
            int i => i,
            long l => (int)l,
            decimal d => (int)d,
            double dbl => (int)dbl,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0
        };
    }

    private static DateTime? GetExtendedDateTime(Subscription sub, string key)
    {
        var raw = GetExtendedString(sub, key);
        return !string.IsNullOrWhiteSpace(raw) &&
               DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string? GetSafeApprovalRedirectUrl(Subscription sub)
    {
        var hasPendingRevision = GetExtendedInt(sub, Constants.ExtendedDataKeys.SubscriptionPendingQuantity) > 0;
        if (sub.Status != SubscriptionStatus.Unpaid && !hasPendingRevision)
        {
            return null;
        }

        var raw = GetExtendedString(sub, Constants.ExtendedDataKeys.SubscriptionApprovalRedirectUrl);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;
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

    private static decimal? GetExtendedDecimal(Subscription sub, string key)
    {
        if (sub.ExtendedData == null || !sub.ExtendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is decimal d)
        {
            return d;
        }

        return unwrapped != null &&
               decimal.TryParse(Convert.ToString(unwrapped, CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static bool IsSavedMethodExpired(int? expiryMonth, int? expiryYear)
    {
        if (!expiryMonth.HasValue || !expiryYear.HasValue)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var fullYear = expiryYear.Value < 100 ? 2000 + expiryYear.Value : expiryYear.Value;
        return fullYear < now.Year || (fullYear == now.Year && expiryMonth.Value < now.Month);
    }

    private static Address? CloneAddressOrNull(Address? source)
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

    private static AddressDto? MapAddressDto(Address? address)
    {
        if (address == null ||
            (string.IsNullOrWhiteSpace(address.AddressOne) &&
             string.IsNullOrWhiteSpace(address.TownCity) &&
             string.IsNullOrWhiteSpace(address.CountryCode)))
        {
            return null;
        }

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    private static async Task<Dictionary<Guid, string>> LoadSavedPaymentMethodLabelsAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Subscription> subscriptions,
        CancellationToken ct)
    {
        var ids = subscriptions
            .Where(s => s.SavedPaymentMethodId.HasValue && s.SavedPaymentMethodId.Value != Guid.Empty)
            .Select(s => s.SavedPaymentMethodId!.Value)
            .Distinct()
            .ToList();

        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await db.SavedPaymentMethods
            .AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .Select(m => new { m.Id, m.DisplayLabel, m.CardBrand, m.Last4 })
            .ToListAsync(ct);

        var map = new Dictionary<Guid, string>(rows.Count);
        foreach (var row in rows)
        {
            var label = !string.IsNullOrWhiteSpace(row.DisplayLabel)
                ? row.DisplayLabel
                : (!string.IsNullOrWhiteSpace(row.Last4) ? $"{row.CardBrand ?? "Card"} ending in {row.Last4}" : "Saved payment method");
            map[row.Id] = label;
        }

        return map;
    }

    private static bool HasFreeRenewalShipping(Subscription s) =>
        s.GetRenewalShipping() is { Mode: RenewalShippingMode.Free } or { Mode: RenewalShippingMode.Charged, Amount: <= 0m };

    private static decimal? GetPendingRenewalTotal(Subscription s)
    {
        // Without a pending quantity, the change waits for an unclear answer of the provider and not for the customer
        var pendingQuantity = GetExtendedInt(s, Constants.ExtendedDataKeys.SubscriptionPendingQuantity);
        if (s.GetPendingRenewalChange() is { } pending)
        {
            return pendingQuantity > 0 ? pending.RenewalTotal : null;
        }

        return pendingQuantity > 0 && pendingQuantity != s.Quantity ? s.Amount * pendingQuantity : null;
    }

    private static SubscriptionListItemDto MapListItem(
        Subscription s,
        IReadOnlyDictionary<string, SubscriptionProviderCapabilitiesDto>? capabilitiesMap = null,
        IReadOnlyDictionary<Guid, string>? savedPaymentMethodLabels = null)
    {
        SubscriptionProviderCapabilitiesDto? capabilities = null;
        if (capabilitiesMap != null && !string.IsNullOrWhiteSpace(s.PaymentProviderAlias))
        {
            capabilitiesMap.TryGetValue(s.PaymentProviderAlias, out capabilities);
        }

        string? savedMethodLabel = null;
        if (s.SavedPaymentMethodId.HasValue && savedPaymentMethodLabels != null)
        {
            savedPaymentMethodLabels.TryGetValue(s.SavedPaymentMethodId.Value, out savedMethodLabel);
        }

        return new SubscriptionListItemDto
        {
            Id = s.Id,
            StoreId = s.StoreId,
            CustomerId = s.CustomerId,
            CustomerEmail = s.Customer?.Email ?? string.Empty,
            CustomerName = s.Customer == null
                ? string.Empty
                : string.Join(" ", new[] { s.Customer.FirstName, s.Customer.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))),
            ProductId = s.ProductId,
            SellingPlanId = s.SellingPlanId,
            SellingPlanName = s.SellingPlan?.Name,
            PlanName = s.PlanName,
            PaymentProviderAlias = s.PaymentProviderAlias,
            ProviderSubscriptionId = s.ProviderSubscriptionId,
            SavedPaymentMethodId = s.SavedPaymentMethodId,
            SavedPaymentMethodLabel = savedMethodLabel,
            Status = s.Status,
            StatusLabel = s.Status.GetStatusLabel(),
            StatusCssClass = s.Status.GetStatusCssClass(),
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
            SkippedBillingCyclesCount = s.SkippedBillingCyclesCount,
            NextDeliverySkippedUntilUtc = s.NextDeliverySkippedUntilUtc,
            CancelAtPeriodEnd = s.CancelAtPeriodEnd,
            IsPaused = s.IsPaused,
            IsDigitalProduct = s.Product?.ProductRoot?.IsDigitalProduct ?? false,
            ShippingAddress = MapAddressDto(s.ShippingAddress),
            EstimatedShippingCost = s.GetRenewalShippingAmount(),
            RenewalTotal = s.GetRenewalTotal(),
            HasFreeRenewalShipping = HasFreeRenewalShipping(s),
            PendingRenewalTotal = GetPendingRenewalTotal(s),
            ShippingServiceName = GetExtendedString(s, Constants.ExtendedDataKeys.SubscriptionShippingServiceName),
            PaymentFailureCount = GetExtendedInt(s, Constants.ExtendedDataKeys.SubscriptionPaymentFailureCount),
            ApprovalRedirectUrl = GetSafeApprovalRedirectUrl(s),
            Capabilities = capabilities,
            DateCreated = s.DateCreated
        };
    }

    private static SubscriptionDetailDto MapDetail(
        Subscription s,
        IReadOnlyDictionary<string, SubscriptionProviderCapabilitiesDto>? capabilitiesMap = null,
        IReadOnlyDictionary<Guid, string>? savedPaymentMethodLabels = null)
    {
        SubscriptionProviderCapabilitiesDto? capabilities = null;
        if (capabilitiesMap != null && !string.IsNullOrWhiteSpace(s.PaymentProviderAlias))
        {
            capabilitiesMap.TryGetValue(s.PaymentProviderAlias, out capabilities);
        }

        string? savedMethodLabel = null;
        if (s.SavedPaymentMethodId.HasValue && savedPaymentMethodLabels != null)
        {
            savedPaymentMethodLabels.TryGetValue(s.SavedPaymentMethodId.Value, out savedMethodLabel);
        }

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
            SellingPlanId = s.SellingPlanId,
            SellingPlanName = s.SellingPlan?.Name,
            ProductName = s.Product?.Name ?? s.Product?.ProductRoot?.RootName,
            ProductSku = s.Product?.Sku,
            PlanName = s.PlanName,
            PaymentProviderAlias = s.PaymentProviderAlias,
            ProviderSubscriptionId = s.ProviderSubscriptionId,
            ProviderCustomerId = s.ProviderCustomerId,
            ProviderPlanId = s.ProviderPlanId,
            SavedPaymentMethodId = s.SavedPaymentMethodId,
            SavedPaymentMethodLabel = savedMethodLabel,
            Status = s.Status,
            StatusLabel = s.Status.GetStatusLabel(),
            StatusCssClass = s.Status.GetStatusCssClass(),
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
            SkippedBillingCyclesCount = s.SkippedBillingCyclesCount,
            NextDeliverySkippedUntilUtc = s.NextDeliverySkippedUntilUtc,
            CancelAtPeriodEnd = s.CancelAtPeriodEnd,
            CancelledAt = s.CancelledAt,
            EndedAt = s.EndedAt,
            CancellationReason = s.CancellationReason,
            IsPaused = s.IsPaused,
            PausedAt = s.PausedAt,
            ResumeAt = s.ResumeAt,
            IsDigitalProduct = s.Product?.ProductRoot?.IsDigitalProduct ?? false,
            ShippingAddress = MapAddressDto(s.ShippingAddress),
            EstimatedShippingCost = s.GetRenewalShippingAmount(),
            RenewalTotal = s.GetRenewalTotal(),
            HasFreeRenewalShipping = HasFreeRenewalShipping(s),
            PendingRenewalTotal = GetPendingRenewalTotal(s),
            ShippingServiceName = GetExtendedString(s, Constants.ExtendedDataKeys.SubscriptionShippingServiceName),
            PaymentFailureCount = GetExtendedInt(s, Constants.ExtendedDataKeys.SubscriptionPaymentFailureCount),
            LastPaymentFailedAtUtc = GetExtendedDateTime(s, Constants.ExtendedDataKeys.SubscriptionLastPaymentFailedAtUtc),
            LastPaymentFailureReason = GetExtendedString(s, Constants.ExtendedDataKeys.SubscriptionLastPaymentFailureReason),
            ApprovalRedirectUrl = GetSafeApprovalRedirectUrl(s),
            Capabilities = capabilities,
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

    private async Task LogSubscriptionAuditAsync(
        Subscription subscription,
        string actionDescription,
        string detail,
        Dictionary<string, object>? extendedData = null)
    {
        if (auditTrailService == null)
        {
            return;
        }

        try
        {
            await auditTrailService.LogAsync(new LogAuditEntryParameters
            {
                StoreId = subscription.StoreId ?? storeContext?.GetStampStoreId(),
                EntityType = "Subscription",
                EntityId = subscription.Id,
                EntityReference = subscription.ProviderSubscriptionId,
                Action = AuditAction.Updated,
                ActionDescription = $"{actionDescription}: {detail}",
                ExtendedData = extendedData
            }, CancellationToken.None);
        }
        catch
        {
            // Non-fatal audit logging failure
        }
    }
}
