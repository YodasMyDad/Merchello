using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Tests for the RatesIncludeTax flag on shipping providers and proportional shipping tax recalculation.
/// Verifies exact TaxCalculationRequest.ShippingAmount, Invoice.Tax, and Invoice.Total persistence.
/// </summary>
[Collection("Integration Tests")]
public class ShippingTaxRatesIncludeTaxTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShippingTaxRatesIncludeTaxTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private (InvoiceService Service, List<TaxCalculationRequest> CapturedRequests) CreateInvoiceServiceWithCustomMocks(
        Func<string, RegisteredShippingProvider?> providerLookup)
    {
        var scopeProvider = CreateScopeProvider();
        var shippingServiceMock = new Mock<IShippingService>();

        shippingServiceMock
            .Setup(x => x.GetShippingOptionByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken ct) => new ShippingOption
            {
                Id = id,
                Name = "Test Shipping",
                ProviderKey = id.ToString()
            });

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, bool enabled, CancellationToken ct) => providerLookup(key));

        var inventoryService = new Mock<IInventoryService>().Object;
        var statusHandler = _fixture.GetService<IOrderStatusHandler>();
        var paymentService = new Mock<IPaymentService>().Object;
        var customerService = new Mock<ICustomerService>().Object;
        var checkoutDiscountService = new Lazy<ICheckoutDiscountService>(() => new Mock<ICheckoutDiscountService>().Object);
        var notificationPublisher = new Mock<IMerchelloNotificationPublisher>().Object;
        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock.Setup(x => x.GetRateQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(1m, DateTime.UtcNow, "mock"));
        var settings = Options.Create(new MerchelloSettings { DefaultRounding = MidpointRounding.AwayFromZero, StoreCurrencyCode = "USD" });
        var currencyService = new CurrencyService(settings);
        var taxCalculationService = new TaxCalculationService(currencyService);
        var lineItemFactory = new LineItemFactory(currencyService);
        var lineItemService = new LineItemService(currencyService, taxCalculationService, lineItemFactory);
        var discountService = new Mock<IDiscountService>().Object;

        var capturedRequests = new List<TaxCalculationRequest>();
        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        var externalTaxProvider = CreateMockCapturingTaxProvider(capturedRequests);
        taxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(externalTaxProvider);
        taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(10m));

        var taxOrchestrationService = new TaxOrchestrationService(
            taxProviderManagerMock.Object,
            NullLogger<TaxOrchestrationService>.Instance);

        var logger = new Mock<ILogger<InvoiceService>>().Object;
        var invoiceFactory = new InvoiceFactory(currencyService);
        var orderFactory = new OrderFactory();
        var shippingCostResolver = new ShippingCostResolver();
        var addressFactory = new AddressFactory();

        var service = new InvoiceService(
            scopeProvider,
            shippingServiceMock.Object,
            shippingCostResolver,
            shippingProviderManagerMock.Object,
            inventoryService,
            statusHandler,
            paymentService,
            customerService,
            checkoutDiscountService,
            notificationPublisher,
            exchangeRateCacheMock.Object,
            currencyService,
            lineItemService,
            discountService,
            taxProviderManagerMock.Object,
            invoiceFactory,
            orderFactory,
            lineItemFactory,
            addressFactory,
            settings,
            logger,
            taxOrchestrationService: taxOrchestrationService);

        return (service, capturedRequests);
    }

    private static RegisteredTaxProvider CreateMockCapturingTaxProvider(List<TaxCalculationRequest> capturedRequests)
    {
        var taxProviderMock = new Mock<ITaxProvider>();
        taxProviderMock
            .Setup(x => x.CalculateOrderTaxAsync(It.IsAny<TaxCalculationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TaxCalculationRequest req, CancellationToken ct) =>
            {
                capturedRequests.Add(req);
                var lineResults = req.LineItems
                    .Select(li =>
                    {
                        var lineTotal = li.Amount * li.Quantity;
                        var lineTax = li.IsTaxable ? Math.Round(lineTotal * 0.10m, 2, MidpointRounding.AwayFromZero) : 0m;
                        return new LineTaxResult
                        {
                            LineItemId = li.LineItemId,
                            Sku = li.Sku,
                            TaxRate = li.IsTaxable ? 10m : 0m,
                            TaxAmount = lineTax,
                            IsTaxable = li.IsTaxable
                        };
                    })
                    .ToList();
                var lineTaxTotal = lineResults.Sum(r => r.TaxAmount);
                var shippingTax = Math.Round(req.ShippingAmount * 0.10m, 2, MidpointRounding.AwayFromZero);

                return new TaxCalculationResult
                {
                    Success = true,
                    TotalTax = lineTaxTotal + shippingTax,
                    ShippingTax = shippingTax,
                    LineResults = lineResults
                };
            });

        taxProviderMock.Setup(x => x.Metadata).Returns(new TaxProviderMetadata(
            Alias: "capturing-tax",
            DisplayName: "Capturing Tax Provider",
            Icon: null,
            Description: null,
            SupportsRealTimeCalculation: true,
            RequiresApiCredentials: false
        ));

        var setting = new TaxProviderSetting
        {
            ProviderKey = "capturing-tax",
            IsEnabled = true
        };

        return new RegisteredTaxProvider(taxProviderMock.Object, setting, configuration: null);
    }

    private static RegisteredShippingProvider CreateMockShippingProvider(string key, bool ratesIncludeTax)
    {
        var shippingProviderMock = new Mock<IShippingProvider>();
        shippingProviderMock.Setup(x => x.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = key,
            DisplayName = $"Test Provider ({key})",
            RatesIncludeTax = ratesIncludeTax
        });

        var config = new ShippingProviderConfiguration
        {
            ProviderKey = key,
            IsEnabled = true
        };

        return new RegisteredShippingProvider(shippingProviderMock.Object, config);
    }

    private IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProvider()
    {
        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns(() =>
            {
                var dbContext = _fixture.CreateDbContext();
                var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<Invoice?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<Invoice?>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<List<Invoice>>>>()))
                    .Returns((Func<MerchelloDbContext, Task<List<Invoice>>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<ShippingOption?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<ShippingOption?>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<int>>>()))
                    .Returns((Func<MerchelloDbContext, Task<int>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<bool>>>()))
                    .Returns((Func<MerchelloDbContext, Task<bool>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<Order?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<Order?>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<List<Order>>>>()))
                    .Returns((Func<MerchelloDbContext, Task<List<Order>>> func) => func(dbContext));

                scopeMock.Setup(s => s.Complete()).Returns(true);
                scopeMock.Setup(s => s.Dispose()).Callback(dbContext.Dispose);

                return scopeMock.Object;
            });

        return scopeProviderMock.Object;
    }

    private async Task<Invoice> ReloadInvoiceAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Invoices
            .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .SingleAsync(i => i.Id == invoiceId);
    }

    #region RatesIncludeTax Tests

    [Fact]
    public async Task CalculateShippingTax_WhenProviderNotFound_TaxesFullShippingAmount()
    {
        var (invoiceService, capturedRequests) = CreateInvoiceServiceWithCustomMocks(providerLookup: _ => null);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoiceWithOrders(orderCount: 1, lineItemsPerOrder: 1, itemPrice: 100m);

        var order = invoice.Orders!.First();
        order.ShippingCost = 20m;
        order.ShippingOptionId = Guid.NewGuid();
        var lineItem = order.LineItems!.First();
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 10m;
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "US");
        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        capturedRequests.Count.ShouldBe(1);
        capturedRequests[0].ShippingAmount.ShouldBe(20m);
        reloaded.SubTotal.ShouldBe(100m);
        reloaded.Tax.ShouldBe(12m); // $10 item tax + $2 shipping tax (10% of $20)
        reloaded.Total.ShouldBe(132m); // $100 + $20 + $12
    }

    [Fact]
    public async Task CalculateShippingTax_WhenRatesIncludeTaxIsFalse_TaxesFullShippingAmount()
    {
        var shippingOptionId = Guid.NewGuid();
        var provider = CreateMockShippingProvider(shippingOptionId.ToString(), ratesIncludeTax: false);

        var (invoiceService, capturedRequests) = CreateInvoiceServiceWithCustomMocks(
            providerLookup: key => key == shippingOptionId.ToString() ? provider : null);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoiceWithOrders(orderCount: 1, lineItemsPerOrder: 1, itemPrice: 100m);

        var order = invoice.Orders!.First();
        order.ShippingCost = 20m;
        order.ShippingOptionId = shippingOptionId;
        var lineItem = order.LineItems!.First();
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 10m;
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "US");
        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        capturedRequests.Count.ShouldBe(1);
        capturedRequests[0].ShippingAmount.ShouldBe(20m);
        reloaded.SubTotal.ShouldBe(100m);
        reloaded.Tax.ShouldBe(12m); // $10 item tax + $2 shipping tax
        reloaded.Total.ShouldBe(132m);
    }

    [Fact]
    public async Task CalculateShippingTax_WhenRatesIncludeTaxIsTrue_ExcludesShippingFromTaxCalculation()
    {
        var shippingOptionId = Guid.NewGuid();
        var provider = CreateMockShippingProvider(shippingOptionId.ToString(), ratesIncludeTax: true);

        var (invoiceService, capturedRequests) = CreateInvoiceServiceWithCustomMocks(
            providerLookup: key => key == shippingOptionId.ToString() ? provider : null);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoiceWithOrders(orderCount: 1, lineItemsPerOrder: 1, itemPrice: 100m);

        var order = invoice.Orders!.First();
        order.ShippingCost = 20m;
        order.ShippingOptionId = shippingOptionId;
        var lineItem = order.LineItems!.First();
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 10m;
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "US");
        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        capturedRequests.Count.ShouldBe(1);
        capturedRequests[0].ShippingAmount.ShouldBe(0m);
        reloaded.SubTotal.ShouldBe(100m);
        reloaded.Tax.ShouldBe(10m); // $10 item tax + $0 shipping tax (RatesIncludeTax = true)
        reloaded.Total.ShouldBe(130m); // $100 + $20 + $10
    }

    [Fact]
    public async Task CalculateShippingTax_WithMixedProviders_OnlyTaxesTaxExclusiveShipping()
    {
        var shippingOptionId1 = Guid.NewGuid();
        var shippingOptionId2 = Guid.NewGuid();
        var provider1 = CreateMockShippingProvider(shippingOptionId1.ToString(), ratesIncludeTax: false);
        var provider2 = CreateMockShippingProvider(shippingOptionId2.ToString(), ratesIncludeTax: true);

        var (invoiceService, capturedRequests) = CreateInvoiceServiceWithCustomMocks(
            providerLookup: key =>
            {
                if (key == shippingOptionId1.ToString()) return provider1;
                if (key == shippingOptionId2.ToString()) return provider2;
                return null;
            });

        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse1 = dataBuilder.CreateWarehouse(name: "Warehouse 1");
        var warehouse2 = dataBuilder.CreateWarehouse(name: "Warehouse 2");
        var shippingOption1 = dataBuilder.CreateShippingOption(warehouse: warehouse1, fixedCost: 15m);
        var shippingOption2 = dataBuilder.CreateShippingOption(warehouse: warehouse2, fixedCost: 25m);
        var customer = dataBuilder.CreateCustomer();

        var invoice = dataBuilder.CreateInvoice(customer.Email, 200m, customer);
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "US");

        var order1 = dataBuilder.CreateOrder(invoice, warehouse1, shippingOption1);
        order1.ShippingCost = 15m;
        order1.ShippingOptionId = shippingOptionId1;
        var li1 = dataBuilder.CreateLineItem(order1, name: "Item 1", amount: 50m, isTaxable: true, taxRate: 10m);
        li1.TaxRate = 10m;

        var order2 = dataBuilder.CreateOrder(invoice, warehouse2, shippingOption2);
        order2.ShippingCost = 25m;
        order2.ShippingOptionId = shippingOptionId2;
        var li2 = dataBuilder.CreateLineItem(order2, name: "Item 2", amount: 50m, isTaxable: true, taxRate: 10m);
        li2.TaxRate = 10m;

        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        capturedRequests.Count.ShouldBe(1);
        capturedRequests[0].ShippingAmount.ShouldBe(15m); // Only $15 from provider1 (RatesIncludeTax = false)
        reloaded.SubTotal.ShouldBe(100m);
        reloaded.Tax.ShouldBe(11.50m); // $10 item tax + $1.50 shipping tax ($15 * 10%)
        reloaded.Total.ShouldBe(151.50m); // $100 + $40 shipping + $11.50 tax
    }

    [Fact]
    public async Task CalculateShippingTax_WhenAllProvidersHaveRatesIncludeTax_ReturnsZeroShippingTax()
    {
        var shippingOptionId1 = Guid.NewGuid();
        var shippingOptionId2 = Guid.NewGuid();
        var provider1 = CreateMockShippingProvider(shippingOptionId1.ToString(), ratesIncludeTax: true);
        var provider2 = CreateMockShippingProvider(shippingOptionId2.ToString(), ratesIncludeTax: true);

        var (invoiceService, capturedRequests) = CreateInvoiceServiceWithCustomMocks(
            providerLookup: key =>
            {
                if (key == shippingOptionId1.ToString()) return provider1;
                if (key == shippingOptionId2.ToString()) return provider2;
                return null;
            });

        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse1 = dataBuilder.CreateWarehouse(name: "Warehouse 1");
        var warehouse2 = dataBuilder.CreateWarehouse(name: "Warehouse 2");
        var shippingOption1 = dataBuilder.CreateShippingOption(warehouse: warehouse1, fixedCost: 15m);
        var shippingOption2 = dataBuilder.CreateShippingOption(warehouse: warehouse2, fixedCost: 25m);
        var customer = dataBuilder.CreateCustomer();

        var invoice = dataBuilder.CreateInvoice(customer.Email, 200m, customer);
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "US");

        var order1 = dataBuilder.CreateOrder(invoice, warehouse1, shippingOption1);
        order1.ShippingCost = 15m;
        order1.ShippingOptionId = shippingOptionId1;
        dataBuilder.CreateLineItem(order1, name: "Item 1", amount: 50m, isTaxable: true, taxRate: 10m);

        var order2 = dataBuilder.CreateOrder(invoice, warehouse2, shippingOption2);
        order2.ShippingCost = 25m;
        order2.ShippingOptionId = shippingOptionId2;
        dataBuilder.CreateLineItem(order2, name: "Item 2", amount: 50m, isTaxable: true, taxRate: 10m);

        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        capturedRequests.Count.ShouldBe(1);
        capturedRequests[0].ShippingAmount.ShouldBe(0m);
        reloaded.SubTotal.ShouldBe(100m);
        reloaded.Tax.ShouldBe(10m); // $10 item tax + $0 shipping tax
        reloaded.Total.ShouldBe(150m); // $100 + $40 shipping + $10 tax
    }

    [Fact]
    public async Task CalculateShippingTax_WhenNoShippingCost_ReturnsZeroShippingTax()
    {
        var (invoiceService, capturedRequests) = CreateInvoiceServiceWithCustomMocks(providerLookup: _ => null);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoiceWithOrders(orderCount: 1, lineItemsPerOrder: 1, itemPrice: 100m);

        var order = invoice.Orders!.First();
        order.ShippingCost = 0m;
        var lineItem = order.LineItems!.First();
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 10m;
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "US");
        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        capturedRequests.Count.ShouldBe(1);
        capturedRequests[0].ShippingAmount.ShouldBe(0m);
        reloaded.SubTotal.ShouldBe(100m);
        reloaded.Tax.ShouldBe(10m);
        reloaded.Total.ShouldBe(110m);
    }

    #endregion

    #region Proportional Shipping Tax Tests

    private InvoiceService CreateInvoiceServiceWithProportionalTaxMock(MerchelloDbContext sharedDbContext)
    {
        var scopeProvider = CreateScopeProviderWithSharedContext(sharedDbContext);
        var shippingServiceMock = new Mock<IShippingService>();

        shippingServiceMock
            .Setup(x => x.GetShippingOptionByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken ct) => new ShippingOption
            {
                Id = id,
                Name = "Test Shipping",
                ProviderKey = id.ToString()
            });

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        var provider = CreateMockShippingProvider("test-provider", ratesIncludeTax: false);
        shippingProviderManagerMock
            .Setup(x => x.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(provider);

        var inventoryService = new Mock<IInventoryService>().Object;
        var statusHandler = _fixture.GetService<IOrderStatusHandler>();
        var paymentService = new Mock<IPaymentService>().Object;
        var customerService = new Mock<ICustomerService>().Object;
        var checkoutDiscountService = new Lazy<ICheckoutDiscountService>(() => new Mock<ICheckoutDiscountService>().Object);
        var notificationPublisher = new Mock<IMerchelloNotificationPublisher>().Object;
        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock.Setup(x => x.GetRateQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(1m, DateTime.UtcNow, "mock"));

        var settings = Options.Create(new MerchelloSettings
        {
            DefaultRounding = MidpointRounding.AwayFromZero,
            StoreCurrencyCode = "GBP"
        });
        var currencyService = new CurrencyService(settings);
        var taxCalculationService = new TaxCalculationService(currencyService);
        var lineItemFactory = new LineItemFactory(currencyService);
        var lineItemService = new LineItemService(currencyService, taxCalculationService, lineItemFactory);
        var discountService = new Mock<IDiscountService>().Object;

        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());

        var logger = new Mock<ILogger<InvoiceService>>().Object;
        var invoiceFactory = new InvoiceFactory(currencyService);
        var orderFactory = new OrderFactory();
        var shippingCostResolver = new ShippingCostResolver();
        var addressFactory = new AddressFactory();

        return new InvoiceService(
            scopeProvider,
            shippingServiceMock.Object,
            shippingCostResolver,
            shippingProviderManagerMock.Object,
            inventoryService,
            statusHandler,
            paymentService,
            customerService,
            checkoutDiscountService,
            notificationPublisher,
            exchangeRateCacheMock.Object,
            currencyService,
            lineItemService,
            discountService,
            taxProviderManagerMock.Object,
            invoiceFactory,
            orderFactory,
            lineItemFactory,
            addressFactory,
            settings,
            logger);
    }

    private static IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProviderWithSharedContext(MerchelloDbContext sharedDbContext)
    {
        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns(() =>
            {
                var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<Invoice?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<Invoice?>> func) => func(sharedDbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<List<Invoice>>>>()))
                    .Returns((Func<MerchelloDbContext, Task<List<Invoice>>> func) => func(sharedDbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<ShippingOption?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<ShippingOption?>> func) => func(sharedDbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<int>>>()))
                    .Returns((Func<MerchelloDbContext, Task<int>> func) => func(sharedDbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<bool>>>()))
                    .Returns((Func<MerchelloDbContext, Task<bool>> func) => func(sharedDbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<Order?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<Order?>> func) => func(sharedDbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<List<Order>>>>()))
                    .Returns((Func<MerchelloDbContext, Task<List<Order>>> func) => func(sharedDbContext));

                scopeMock.Setup(s => s.Complete()).Returns(true);
                scopeMock.Setup(s => s.Dispose());

                return scopeMock.Object;
            });

        return scopeProviderMock.Object;
    }

    [Fact]
    public async Task RecalculateInvoiceTotals_ProportionalShipping_ConfiguresProportionalTaxMode()
    {
        var invoiceService = CreateInvoiceServiceWithProportionalTaxMock(_fixture.CreateDbContext());
        var dataBuilder = _fixture.CreateDataBuilder();

        var customer = dataBuilder.CreateCustomer();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption(warehouse: warehouse, fixedCost: 10m);

        var invoice = dataBuilder.CreateInvoice(customer.Email, 0m, customer);
        invoice.CurrencyCode = "GBP";
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "GB");

        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        order.ShippingCost = 10m;
        order.ShippingOptionId = Guid.NewGuid();

        var lineItem1 = dataBuilder.CreateLineItem(order, name: "Standard Rate Item", amount: 100m, isTaxable: true, taxRate: 20m);
        lineItem1.Quantity = 1;

        var lineItem2 = dataBuilder.CreateLineItem(order, name: "Reduced Rate Item", amount: 100m, isTaxable: true, taxRate: 5m);
        lineItem2.Quantity = 1;

        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        // Line tax = £100*20% (£20) + £100*5% (£5) = £25.00
        // Weighted proportional rate = 25 / 200 = 12.5%; Shipping tax = £10 * 12.5% = £1.25
        reloaded.SubTotal.ShouldBe(200m);
        reloaded.Tax.ShouldBe(26.25m);
        reloaded.Total.ShouldBe(236.25m); // £200 + £10 + £26.25
        reloaded.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var rawRate).ShouldBeTrue();
        Convert.ToDecimal(rawRate.UnwrapJsonElement()).ShouldBe(12.5m);
    }

    [Fact]
    public async Task RecalculateInvoiceTotals_ProportionalShipping_WithSingleTaxRate_ProcessesSuccessfully()
    {
        var invoiceService = CreateInvoiceServiceWithProportionalTaxMock(_fixture.CreateDbContext());
        var dataBuilder = _fixture.CreateDataBuilder();

        var customer = dataBuilder.CreateCustomer();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption(warehouse: warehouse, fixedCost: 10m);

        var invoice = dataBuilder.CreateInvoice(customer.Email, 0m, customer);
        invoice.CurrencyCode = "GBP";
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "GB");

        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        order.ShippingCost = 10m;
        order.ShippingOptionId = Guid.NewGuid();

        var lineItem1 = dataBuilder.CreateLineItem(order, name: "Item 1", amount: 100m, isTaxable: true, taxRate: 20m);
        lineItem1.Quantity = 1;

        var lineItem2 = dataBuilder.CreateLineItem(order, name: "Item 2", amount: 50m, isTaxable: true, taxRate: 20m);
        lineItem2.Quantity = 1;

        await dataBuilder.SaveChangesAsync();
        var reloaded = await ReloadInvoiceAsync(invoice.Id);

        var error = await invoiceService.RecalculateInvoiceTotalsAsync(reloaded, reloaded.Orders!.ToList(), CancellationToken.None);

        error.ShouldBeNull();
        // Line tax = (£100 + £50) * 20% = £30.00; Proportional shipping tax = £10 * 20% = £2.00
        reloaded.SubTotal.ShouldBe(150m);
        reloaded.Tax.ShouldBe(32m);
        reloaded.Total.ShouldBe(192m); // £150 + £10 + £32
        reloaded.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var rawRate).ShouldBeTrue();
        Convert.ToDecimal(rawRate.UnwrapJsonElement()).ShouldBe(20m);
    }

    #endregion
}
