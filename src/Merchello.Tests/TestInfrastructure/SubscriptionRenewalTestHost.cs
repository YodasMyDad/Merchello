using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Merchello.Core.Warehouses.Models;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The real subscription services with a payment provider that records what it is asked, and paid orders to start from.
/// </summary>
public sealed class SubscriptionRenewalTestHost
{
    public const string ProviderAlias = "stripe";

    private readonly ServiceTestFixture _fixture;
    private readonly RegisteredPaymentProvider _registered;

    public SubscriptionRenewalTestHost(
        ServiceTestFixture fixture,
        MerchelloSettings? settings = null,
        IInventoryService? inventoryService = null,
        IFulfilmentSubmissionService? fulfilment = null,
        IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider = null,
        IMerchelloNotificationPublisher? notifications = null)
    {
        _fixture = fixture;
        Settings = settings ?? new MerchelloSettings();
        Settings.StoreCurrencyCode = "GBP";
        Settings.DefaultShippingCountry = "GB";
        Settings.HomeTaxCountryCode = "GB";
        fixture.SetExchangeRate("GBP", "GBP", 1m);

        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        var runtime = new MerchelloStoreRuntimeSettings { Merchello = Settings };
        storeSettings.Setup(s => s.GetRuntimeSettings()).Returns(runtime);
        storeSettings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtime);

        var provider = new Mock<IPaymentProvider>();
        var subscriptionProvider = provider.As<ISubscriptionPaymentProvider>();
        subscriptionProvider.SetupGet(p => p.SubscriptionCapabilities).Returns(() => Capabilities);
        subscriptionProvider
            .Setup(p => p.CreateSubscriptionAsync(It.IsAny<CreateProviderSubscriptionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateProviderSubscriptionRequest request, CancellationToken _) =>
            {
                Created.Add(request);
                return OnCreate(request);
            });
        subscriptionProvider
            .Setup(p => p.UpdateSubscriptionRenewalAmountAsync(It.IsAny<UpdateProviderSubscriptionAmountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UpdateProviderSubscriptionAmountRequest request, CancellationToken _) =>
            {
                AmountUpdates.Add(request);
                return OnUpdateAmount(request);
            });
        subscriptionProvider
            .Setup(p => p.UpdateSubscriptionQuantityAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, int quantity, decimal unitAmount, CancellationToken _) =>
            {
                QuantityUpdates.Add(quantity);
                return OnUpdateQuantity(id, quantity, unitAmount);
            });
        subscriptionProvider
            .Setup(p => p.PauseSubscriptionAsync(It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, DateTime? _, CancellationToken _) => ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Paused));
        subscriptionProvider
            .Setup(p => p.ResumeSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Active));
        subscriptionProvider
            .Setup(p => p.SkipNextBillingAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns((string id, DateTime next, CancellationToken _) => OnSkip(id, next));
        subscriptionProvider
            .Setup(p => p.GetProviderSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => OnLookUp(id));
        subscriptionProvider
            .Setup(p => p.UpdateSubscriptionPaymentMethodAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, string _, CancellationToken _) => ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Active));
        _registered = new RegisteredPaymentProvider(provider.Object, ProviderSetting);
        var providers = new Mock<IPaymentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ProviderSetting == null ? _registered : new RegisteredPaymentProvider(provider.Object, ProviderSetting));
        providers
            .Setup(m => m.GetAvailableProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        providers
            .Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => EnabledProviders.Select(CreateEnabledProvider).ToList());

        var scopes = scopeProvider ?? fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var currencies = fixture.GetService<ICurrencyService>();
        var taxes = fixture.GetService<ITaxService>();
        Quotes = new SubscriptionRenewalQuoteService(
            scopes,
            currencies,
            fixture.GetService<IShippingCostResolver>(),
            taxes,
            fixture.GetService<ITaxProviderManager>(),
            new TaxCalculationService(currencies),
            storeSettings.Object,
            fixture.GetService<IExchangeRateCache>(),
            providers.Object);
        Subscriptions = new SubscriptionService(
            scopes,
            fixture.GetService<SubscriptionFactory>(),
            fixture.GetService<InvoiceFactory>(),
            fixture.GetService<PaymentFactory>(),
            providers.Object,
            currencies,
            fixture.GetService<IExchangeRateCache>(),
            notifications ?? Notifications.Object,
            NullLogger<SubscriptionService>.Instance,
            storeSettings.Object,
            storeContext: null,
            fixture.GetService<OrderFactory>(),
            taxes,
            fixture.GetService<IInvoiceNumberGenerator>(),
            inventoryService,
            shippingCostResolver: fixture.GetService<IShippingCostResolver>(),
            taxProviderManager: fixture.GetService<ITaxProviderManager>(),
            taxCalculationService: new TaxCalculationService(currencies),
            digitalProductService: DigitalProducts.Object,
            fulfilmentSubmissionService: fulfilment,
            renewalQuoteService: Quotes);
        SetUp = new SubscriptionSetUpService(
            fixture.GetService<IInvoiceService>(),
            Subscriptions,
            Quotes,
            scopes,
            NullLogger<SubscriptionSetUpService>.Instance,
            savedPaymentMethodService: null,
            currencies,
            storeSettings.Object,
            paymentService: fixture.GetService<IPaymentService>(),
            shippingCostResolver: fixture.GetService<IShippingCostResolver>());
    }

    public MerchelloSettings Settings { get; }

    public SubscriptionRenewalQuoteService Quotes { get; }

    public SubscriptionService Subscriptions { get; }

    public SubscriptionSetUpService SetUp { get; }

    public List<CreateProviderSubscriptionRequest> Created { get; } = [];

    public List<UpdateProviderSubscriptionAmountRequest> AmountUpdates { get; } = [];

    public List<int> QuantityUpdates { get; } = [];

    public Mock<IMerchelloNotificationPublisher> Notifications { get; } = new();

    public Mock<IDigitalProductService> DigitalProducts { get; } = new();

    public PaymentProviderSetting? ProviderSetting { get; set; }

    /// <summary>
    /// The payment providers that shoppers can subscribe with. Orders are paid with <see cref="ProviderAlias"/>.
    /// </summary>
    public List<string> EnabledProviders { get; } = [ProviderAlias];

    public SubscriptionProviderCapabilities Capabilities { get; set; } = new()
    {
        SupportsSubscriptions = true,
        SupportsQuantityChange = true,
        SupportsPaymentMethodChange = true,
        SupportsRenewalShipping = true,
        SupportsSafeCreateRetry = true,
        SupportsPause = true,
        SupportsSkipNextBilling = true
    };

    public Func<CreateProviderSubscriptionRequest, ProviderSubscriptionResult> OnCreate { get; set; } =
        _ => ProviderSubscriptionResult.Succeeded($"sub_{Guid.NewGuid():N}", SubscriptionStatus.Active);

    public Func<UpdateProviderSubscriptionAmountRequest, ProviderSubscriptionResult> OnUpdateAmount { get; set; } =
        request => ProviderSubscriptionResult.Succeeded(request.ProviderSubscriptionId, SubscriptionStatus.Active);

    /// <summary>
    /// The answer for a subscription ID, a quantity and the price of one.
    /// </summary>
    public Func<string, int, decimal, ProviderSubscriptionResult> OnUpdateQuantity { get; set; } =
        (id, _, _) => ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Active);

    public Func<string, DateTime, Task<ProviderSubscriptionResult>> OnSkip { get; set; } =
        (id, next) => Task.FromResult(ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Active, nextBillingDateUtc: next));

    public Func<string, ProviderSubscriptionResult> OnLookUp { get; set; } =
        id => ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Active);

    public Warehouse Warehouse { get; private set; } = null!;

    public ShippingOption Delivery { get; private set; } = null!;

    public Product Product { get; private set; } = null!;

    public SellingPlan Plan { get; private set; } = null!;

    /// <summary>
    /// An unpaid order for one subscribed product, as checkout makes it. Prices are in the invoice currency.
    /// </summary>
    /// <param name="price">The price on the invoice, with tax when the store's prices include tax.</param>
    /// <param name="deliveryCost">The flat rate in GBP.</param>
    /// <param name="total">What the order cost.</param>
    /// <param name="linePricesIncludeTax">Whether the price comes from a price list with prices of its own kind.</param>
    public async Task<Invoice> CreateOrderAsync(
        decimal price = 10m,
        decimal deliveryCost = 4m,
        decimal total = 0m,
        int quantity = 1,
        decimal taxRate = 0m,
        bool hasFreeRenewalShipping = false,
        string? stripePriceId = null,
        string? payPalPlanId = null,
        bool isTaxExempt = false,
        string currency = "GBP",
        decimal? pricingExchangeRate = null,
        decimal otherProductPrice = 0m,
        decimal otherShippingCost = 0m,
        bool? linePricesIncludeTax = null)
    {
        var data = _fixture.CreateDataBuilder();
        Warehouse = data.CreateWarehouse("Main", "GB");
        data.AddServiceRegion(Warehouse, "GB");
        data.AddServiceRegion(Warehouse, "FR");
        Delivery = data.CreateShippingOption("Standard", Warehouse, fixedCost: deliveryCost);
        var root = data.CreateProductRoot("Coffee", data.CreateTaxGroup("Tax", taxRate));
        Product = data.CreateProduct("Coffee", root, price);
        data.AddWarehouseToProductRoot(root, Warehouse);
        data.CreateProductWarehouse(Product, Warehouse, stock: 100, trackStock: true);
        var group = new SellingPlanGroup { Id = Guid.NewGuid(), Name = "Plans" };
        Plan = new SellingPlan
        {
            Id = Guid.NewGuid(),
            SellingPlanGroupId = group.Id,
            Name = "Every month",
            BillingInterval = BillingInterval.Monthly,
            FreeRenewalShipping = hasFreeRenewalShipping,
            StripePriceId = stripePriceId,
            PayPalPlanId = payPalPlanId
        };
        _fixture.DbContext.SellingPlanGroups.Add(group);
        _fixture.DbContext.SellingPlans.Add(Plan);

        var customer = data.CreateCustomer($"renewal-{Guid.NewGuid():N}@example.com");
        customer.TaxExempt = isTaxExempt;
        var orderCost = deliveryCost + otherShippingCost;
        var invoice = data.CreateInvoice(customer.Email, total > 0m ? total : (price * quantity) + otherProductPrice + orderCost, customer);
        invoice.CurrencyCode = currency;
        invoice.StoreCurrencyCode = "GBP";
        invoice.PricingExchangeRate = pricingExchangeRate;
        invoice.PricesIncludeTax = Settings.PricesIncludeTax;
        invoice.ShippingAddress.CountryCode = "GB";
        invoice.ShippingAddress.CountyState = new();
        invoice.ShippingAddress.PostalCode = Address().PostalCode;
        if (isTaxExempt)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        }

        var order = data.CreateOrder(invoice, Warehouse, Delivery, OrderStatus.ReadyToFulfill);
        order.ShippingCost = pricingExchangeRate is > 0m ? Math.Round(orderCost / pricingExchangeRate.Value, 2) : orderCost;
        order.ShippingProviderKey = "flat-rate";
        var line = data.CreateLineItem(order, Product, name: "Coffee", quantity: quantity, amount: price);
        line.Amount = price;
        line.IsTaxable = taxRate > 0m;
        line.TaxRate = isTaxExempt ? 0m : taxRate;
        line.TaxGroupId = root.TaxGroupId;
        if (linePricesIncludeTax.HasValue)
        {
            line.SetPricesIncludeTax(linePricesIncludeTax.Value);
        }

        line.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        line.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] = BillingInterval.Monthly.ToString();
        line.ExtendedData[Constants.ExtendedDataKeys.SubscriptionSellingPlanId] = Plan.Id.ToString();
        if (otherProductPrice > 0m)
        {
            var other = data.CreateLineItem(order, name: "Mug", amount: otherProductPrice, isTaxable: false, taxRate: 0m);
            other.Amount = otherProductPrice;
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var saved = await _fixture.DbContext.Invoices
            .Include(i => i.Orders!)
            .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .FirstAsync(i => i.Id == invoice.Id);
        await Quotes.RecordOnInvoiceAsync(saved);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return saved;
    }

    /// <summary>
    /// Records the payment and starts the subscriptions, as the payment notification does.
    /// </summary>
    public async Task<Payment> PayAsync(Invoice invoice, decimal? amount = null)
    {
        var payment = await RecordPaymentAsync(invoice, amount);
        await SetUp.SetUpForPaymentAsync(payment);
        _fixture.DbContext.ChangeTracker.Clear();
        return payment;
    }

    public async Task<Payment> RecordPaymentAsync(Invoice invoice, decimal? amount = null)
    {
        var recorded = await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new Core.Payments.Services.Parameters.RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            TransactionId = $"pi_{Guid.NewGuid():N}",
            Amount = amount ?? invoice.Total
        });
        recorded.Success.ShouldBeTrue(string.Join("; ", recorded.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return recorded.ResultObject!;
    }

    public async Task RefundAsync(Payment payment, decimal amount)
    {
        await using var db = _fixture.CreateDbContext();
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = payment.InvoiceId,
            ParentPaymentId = payment.Id,
            Amount = -amount,
            CurrencyCode = payment.CurrencyCode,
            PaymentProviderAlias = payment.PaymentProviderAlias,
            PaymentType = amount == payment.Amount ? PaymentType.Refund : PaymentType.PartialRefund,
            PaymentSuccess = true,
            TransactionId = $"re_{Guid.NewGuid():N}"
        });
        await db.SaveChangesAsync();
    }

    public async Task<Subscription> SubscribeAsync(Invoice invoice)
    {
        await PayAsync(invoice);
        return await GetSubscriptionAsync(invoice);
    }

    public async Task<Subscription> GetSubscriptionAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.SubscriptionInvoices
            .AsNoTracking()
            .Where(si => si.InvoiceId == invoice.Id)
            .Select(si => si.Subscription!)
            .SingleAsync();
    }

    public async Task<List<Subscription>> GetAllSubscriptionsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Subscriptions.AsNoTracking().ToListAsync();
    }

    public async Task<Invoice> LoadInvoiceAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders!).ThenInclude(o => o.LineItems).Include(i => i.Payments).SingleAsync(i => i.Id == id);
    }

    /// <summary>
    /// The provider charged a renewal. Returns the invoice that was made for it.
    /// </summary>
    public async Task<Invoice> RenewAsync(
        Subscription subscription,
        decimal? amount,
        int? quantity = null,
        DateTime? periodStart = null,
        string? providerInvoiceId = null,
        bool isRegularRenewal = false,
        DateTime? periodEnd = null)
    {
        providerInvoiceId ??= $"in_{Guid.NewGuid():N}";
        var result = await Subscriptions.ProcessRenewalWebhookAsync(
            ProviderAlias,
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = subscription.ProviderSubscriptionId,
                ProviderInvoiceId = providerInvoiceId,
                Amount = amount,
                Quantity = quantity,
                CurrentPeriodStartUtc = periodStart,
                CurrentPeriodEndUtc = periodEnd,
                CurrencyCode = subscription.CurrencyCode,
                IsRegularRenewal = isRegularRenewal
            });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        await using var db = _fixture.CreateDbContext();
        var invoiceId = await db.SubscriptionInvoices
            .Where(si => si.ProviderInvoiceId == providerInvoiceId)
            .Select(si => si.InvoiceId)
            .SingleAsync();
        return await LoadInvoiceAsync(invoiceId);
    }

    /// <summary>
    /// The provider reports the subscription with another plan or quantity, as PayPal does when the customer approved a change.
    /// </summary>
    public async Task ReportAsync(Subscription subscription, string? planId = null, int? quantity = null) =>
        (await Subscriptions.ProcessStatusWebhookAsync(
            ProviderAlias,
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = subscription.ProviderSubscriptionId,
                ProviderPlanId = planId,
                Quantity = quantity,
                KeepsStatus = true
            },
            SubscriptionStatus.Active)).Success.ShouldBeTrue();

    /// <summary>
    /// The provider sent an event. Handles it as the webhook endpoint does.
    /// </summary>
    public async Task HandleAsync(WebhookProcessingResult webhook)
    {
        webhook.Success.ShouldBeTrue(webhook.ErrorMessage);
        var handled = webhook.EventType switch
        {
            WebhookEventType.SubscriptionRenewed =>
                await Subscriptions.ProcessRenewalWebhookAsync(ProviderAlias, webhook.SubscriptionData!, webhook.TransactionId),
            WebhookEventType.SubscriptionResumed =>
                await Subscriptions.ProcessStatusWebhookAsync(ProviderAlias, webhook.SubscriptionData!, SubscriptionStatus.Active),
            _ => null
        };
        (handled?.Success ?? true).ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// The customer agrees to <paramref name="confirmedTotal"/> and changes the address of the renewals.
    /// </summary>
    public Task<SubscriptionRenewalChangeResult> MoveAsync(Subscription subscription, Address address, decimal? confirmedTotal = null) =>
        Subscriptions.UpdateShippingAddressAsync(new UpdateSubscriptionShippingAddressParameters
        {
            SubscriptionId = subscription.Id,
            ShippingAddress = address,
            ConfirmedRenewalTotal = confirmedTotal
        });

    /// <summary>
    /// The delivery cost in GBP for one country, as staff set it on the sold option.
    /// </summary>
    public async Task SetDeliveryCostAsync(string countryCode, decimal cost)
    {
        await using var db = _fixture.CreateDbContext();
        var option = await db.ShippingOptions.SingleAsync(o => o.Id == Delivery.Id);
        option.SetShippingCosts([.. option.ShippingCosts.Where(c => c.CountryCode != countryCode), new() { CountryCode = countryCode, Cost = cost }]);
        await db.SaveChangesAsync();
    }

    private static RegisteredPaymentProvider CreateEnabledProvider(string alias)
    {
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = alias, DisplayName = alias });
        provider.As<ISubscriptionPaymentProvider>()
            .SetupGet(p => p.SubscriptionCapabilities)
            .Returns(new SubscriptionProviderCapabilities { SupportsSubscriptions = true });
        return new RegisteredPaymentProvider(provider.Object, setting: null);
    }

    /// <summary>
    /// What the provider takes for each renewal with the last request it was given.
    /// </summary>
    public decimal BilledAtProvider => AmountUpdates.Count > 0 ? AmountUpdates[^1].RenewalTotal : Created[^1].RenewalTotal;

    public static Address Address(string countryCode = "GB", string line = "2 New Street") => new()
    {
        Name = "Test Customer",
        AddressOne = line,
        TownCity = "Town",
        PostalCode = "AB1 2CD",
        CountryCode = countryCode
    };
}
