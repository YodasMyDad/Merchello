using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Handlers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

[Collection("Integration Tests")]
public class SubscriptionCheckoutHandlerTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoiceService;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;
    private readonly ICurrencyService _currencyService;
    private readonly ITaxService _taxService;

    public SubscriptionCheckoutHandlerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _invoiceService = fixture.GetService<IInvoiceService>();
        _scopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _taxService = fixture.GetService<ITaxService>();
    }

    [Fact]
    public async Task S07_02_ConcurrentPaymentCreatedAndCaptured_ProvisionsSubscriptionExactlyOnce()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = dataBuilder.CreateCustomer("sub-race@example.com");
        var productRoot = dataBuilder.CreateProductRoot("Monthly Plan");
        var product = dataBuilder.CreateProduct("Monthly Plan", productRoot, price: 29m);
        var invoice = dataBuilder.CreateInvoice(customer.Email, 29m, customer);
        invoice.CurrencyCode = "GBP";
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        var line = dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 29m, taxRate: 0m);
        line.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        line.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] = BillingInterval.Monthly.ToString();
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var createCount = 0;
        var subFactory = _fixture.GetService<SubscriptionFactory>();
        var subServiceMock = new Mock<ISubscriptionService>();
        subServiceMock
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (CreateSubscriptionParameters p, CancellationToken ct) =>
            {
                Interlocked.Increment(ref createCount);
                await Task.Delay(50, ct);

                var sub = subFactory.Create(
                    customerId: p.CustomerId,
                    productId: p.ProductId,
                    planName: p.PlanName ?? "Plan",
                    paymentProviderAlias: p.PaymentProviderAlias,
                    providerSubscriptionId: $"sub_{Guid.NewGuid():N}",
                    billingInterval: BillingInterval.Monthly,
                    billingIntervalCount: 1,
                    amount: p.UnitAmount ?? 29m,
                    currencyCode: p.CurrencyCode ?? "GBP",
                    quantity: p.Quantity);
                if (p.InitialLineItemId.HasValue)
                {
                    sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionInitialLineItemId] = p.InitialLineItemId.Value.ToString();
                }

                using var scope = _scopeProvider.CreateScope();
                await scope.ExecuteWithContextAsync(async db =>
                {
                    db.Subscriptions.Add(sub);
                    db.SubscriptionInvoices.Add(subFactory.CreateSubscriptionInvoice(sub.Id, invoice.Id, DateTime.UtcNow, DateTime.UtcNow.AddMonths(1)));
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();

                var r = new CrudResult<Subscription> { ResultObject = sub };
                return r;
            });

        var handler = new SubscriptionCheckoutHandler(
            _invoiceService,
            subServiceMock.Object,
            _scopeProvider,
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            currencyService: _currencyService);

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 29m,
            PaymentSuccess = true,
            PaymentProviderAlias = "stripe",
            CaptureStatus = PaymentCaptureStatus.Captured
        };

        await Task.WhenAll(
            Task.Run(() => handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None)),
            Task.Run(() => handler.HandleAsync(new PaymentCapturedNotification(payment, payment.Amount), CancellationToken.None)));

        createCount.ShouldBe(1);
    }

    [Fact]
    public async Task S07_02_MultiLinePartialFailure_RetryProvisionsOnlyUnprovisionedLine()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = dataBuilder.CreateCustomer("sub-multiline@example.com");
        var root1 = dataBuilder.CreateProductRoot("Plan A");
        var prod1 = dataBuilder.CreateProduct("Plan A", root1, price: 10m);
        var root2 = dataBuilder.CreateProductRoot("Plan B");
        var prod2 = dataBuilder.CreateProduct("Plan B", root2, price: 20m);
        var invoice = dataBuilder.CreateInvoice(customer.Email, 30m, customer);
        invoice.CurrencyCode = "GBP";
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        var line1 = dataBuilder.CreateLineItem(order, prod1, quantity: 1, amount: 10m, taxRate: 0m);
        line1.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        var line2 = dataBuilder.CreateLineItem(order, prod2, quantity: 1, amount: 20m, taxRate: 0m);
        line2.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var provisionedLineIds = new List<Guid>();
        var failSecondLineOnce = true;
        var subFactory = _fixture.GetService<SubscriptionFactory>();
        var subServiceMock = new Mock<ISubscriptionService>();
        subServiceMock
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (CreateSubscriptionParameters p, CancellationToken ct) =>
            {
                if (p.InitialLineItemId == line2.Id && failSecondLineOnce)
                {
                    failSecondLineOnce = false;
                    var fail = new CrudResult<Subscription>();
                    fail.AddErrorMessage("Transient gateway timeout");
                    return fail;
                }

                provisionedLineIds.Add(p.InitialLineItemId!.Value);
                var sub = subFactory.Create(
                    customerId: p.CustomerId,
                    productId: p.ProductId,
                    planName: p.PlanName ?? "Plan",
                    paymentProviderAlias: p.PaymentProviderAlias,
                    providerSubscriptionId: $"sub_{Guid.NewGuid():N}",
                    billingInterval: BillingInterval.Monthly,
                    billingIntervalCount: 1,
                    amount: p.UnitAmount ?? 10m,
                    currencyCode: "GBP",
                    quantity: 1);
                sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionInitialLineItemId] = p.InitialLineItemId.Value.ToString();

                using var scope = _scopeProvider.CreateScope();
                await scope.ExecuteWithContextAsync(async db =>
                {
                    db.Subscriptions.Add(sub);
                    db.SubscriptionInvoices.Add(subFactory.CreateSubscriptionInvoice(sub.Id, invoice.Id, DateTime.UtcNow, DateTime.UtcNow.AddMonths(1)));
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();

                return new CrudResult<Subscription> { ResultObject = sub };
            });

        var handler = new SubscriptionCheckoutHandler(
            _invoiceService,
            subServiceMock.Object,
            _scopeProvider,
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            currencyService: _currencyService);

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 30m,
            PaymentSuccess = true,
            PaymentProviderAlias = "stripe",
            CaptureStatus = PaymentCaptureStatus.Captured
        };

        // Attempt 1: line1 succeeds, line2 fails transiently
        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
        provisionedLineIds.ShouldBe([line1.Id]);

        // Attempt 2: retry skips line1 and provisions line2
        await handler.HandleAsync(new PaymentCapturedNotification(payment, payment.Amount), CancellationToken.None);
        provisionedLineIds.ShouldBe([line1.Id, line2.Id]);
    }

    [Fact]
    public async Task S07_02_GrossPricing_TaxExemptAndCrossBorderDynamicVat_StripsHomeVatRateNotDestinationRate()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "US", TaxPercentage = 0m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "DE", TaxPercentage = 19m });
        var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);

        var productRoot = dataBuilder.CreateProductRoot("Pro Plan", taxGroup);
        var product = dataBuilder.CreateProduct("Pro Plan", productRoot, price: 120m);

        // Case 1: TaxExempt US customer (line.TaxRate = 0m, home rate = 20m) -> UnitAmount must be £100.00 ex-VAT
        var exemptCustomer = dataBuilder.CreateCustomer("us-b2b@example.com");
        var exemptInvoice = dataBuilder.CreateInvoice(exemptCustomer.Email, 100m, exemptCustomer);
        exemptInvoice.CurrencyCode = "GBP";
        exemptInvoice.PricesIncludeTax = true;
        exemptInvoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        var exemptOrder = dataBuilder.CreateOrder(exemptInvoice, warehouse, shippingOption, OrderStatus.Pending);
        var exemptLine = dataBuilder.CreateLineItem(exemptOrder, product, quantity: 1, amount: 120m, taxRate: 0m);
        exemptLine.IsTaxable = true;
        exemptLine.TaxRate = 0m;
        exemptLine.TaxGroupId = taxGroup.Id;
        exemptLine.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;

        // Case 2: Non-exempt DE customer with EnableCrossBorderDynamicVat (line.TaxRate = 19m, home rate = 20m)
        // £120 / 1.20 = £100 net -> £100 * 1.19 = £119.00 DE VAT-inclusive renewal
        var deCustomer = dataBuilder.CreateCustomer("de-sub@example.com");
        var deInvoice = dataBuilder.CreateInvoice(deCustomer.Email, 119m, deCustomer);
        deInvoice.CurrencyCode = "GBP";
        deInvoice.PricesIncludeTax = true;
        deInvoice.ShippingAddress.CountryCode = "DE";
        var deOrder = dataBuilder.CreateOrder(deInvoice, warehouse, shippingOption, OrderStatus.Pending);
        var deLine = dataBuilder.CreateLineItem(deOrder, product, quantity: 1, amount: 120m, taxRate: 19m);
        deLine.IsTaxable = true;
        deLine.TaxRate = 19m;
        deLine.TaxGroupId = taxGroup.Id;
        deLine.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var capturedParams = new List<CreateSubscriptionParameters>();
        var subServiceMock = new Mock<ISubscriptionService>();
        subServiceMock
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Callback<CreateSubscriptionParameters, CancellationToken>((p, _) => capturedParams.Add(p))
            .ReturnsAsync(new CrudResult<Subscription> { ResultObject = new Subscription() });

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "GBP",
                    PricesIncludeTax = true,
                    EnableCrossBorderDynamicVat = true,
                    HomeTaxCountryCode = "GB",
                    DefaultShippingCountry = "GB"
                }
            });

        var handler = new SubscriptionCheckoutHandler(
            _invoiceService,
            subServiceMock.Object,
            _scopeProvider,
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            currencyService: _currencyService,
            taxService: _taxService,
            storeSettingsService: storeSettingsMock.Object);

        await handler.HandleAsync(new PaymentCreatedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = exemptInvoice.Id,
            Amount = 100m,
            PaymentSuccess = true,
            PaymentProviderAlias = "stripe"
        }), CancellationToken.None);

        await handler.HandleAsync(new PaymentCreatedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = deInvoice.Id,
            Amount = 119m,
            PaymentSuccess = true,
            PaymentProviderAlias = "stripe"
        }), CancellationToken.None);

        capturedParams.Count.ShouldBe(2);

        capturedParams[0].UnitAmount.ShouldBe(100.00m);
        capturedParams[0].TaxIncludedInRenewalAmount.ShouldBe(false);

        capturedParams[1].UnitAmount.ShouldBe(119.00m);
        capturedParams[1].TaxIncludedInRenewalAmount.ShouldBe(true);
    }

    [Fact]
    public async Task HomeRateOfZero_RenewsAtThePriceWithTheDestinationTaxAdded()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No VAT at home", 0m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "HU", TaxPercentage = 27m });
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var product = builder.CreateProduct("Plan", builder.CreateProductRoot("Plan", taxGroup), price: 100m);
        var customer = builder.CreateCustomer("hu-sub@example.com");
        var invoice = builder.CreateInvoice(customer.Email, 127m, customer);
        invoice.CurrencyCode = "GBP";
        invoice.PricesIncludeTax = true;
        invoice.ShippingAddress.CountryCode = "HU";
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m), OrderStatus.Pending);
        var line = builder.CreateLineItem(order, product, quantity: 1, amount: 100m, taxRate: 27m);
        line.TaxRate = 27m;
        line.TaxGroupId = taxGroup.Id;
        line.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        CreateSubscriptionParameters? created = null;
        var subscriptions = new Mock<ISubscriptionService>();
        subscriptions
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Callback<CreateSubscriptionParameters, CancellationToken>((p, _) => created = p)
            .ReturnsAsync(new CrudResult<Subscription> { ResultObject = new Subscription() });
        var settings = Mock.Of<IMerchelloStoreSettingsService>(s =>
            s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "GBP",
                    PricesIncludeTax = true,
                    EnableCrossBorderDynamicVat = true,
                    HomeTaxCountryCode = "GB",
                    DefaultShippingCountry = "GB"
                }
            }));

        await new SubscriptionCheckoutHandler(
                _invoiceService,
                subscriptions.Object,
                _scopeProvider,
                NullLogger<SubscriptionCheckoutHandler>.Instance,
                currencyService: _currencyService,
                taxService: _taxService,
                storeSettingsService: settings)
            .HandleAsync(
                new PaymentCreatedNotification(new Payment { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Amount = 127m, PaymentSuccess = true, PaymentProviderAlias = "stripe" }),
                CancellationToken.None);

        created.ShouldNotBeNull().UnitAmount.ShouldBe(127m);
    }
}
