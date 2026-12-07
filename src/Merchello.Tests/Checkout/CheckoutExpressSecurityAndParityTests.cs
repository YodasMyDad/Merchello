using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Regression tests for FIN-01 (Express Checkout PaymentIntent replay),
/// FIN-03 (Express Checkout initial config parity with RatesIncludeTax = true & multi-currency),
/// and FE-02 (DirectForm idempotency key forwarding).
/// </summary>
[Collection("Integration Tests")]
public class CheckoutExpressSecurityAndParityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly ISavedPaymentMethodService _savedPaymentMethodService;
    private readonly ICustomerService _customerService;
    private readonly IShippingService _shippingService;
    private readonly ICurrencyService _currencyService;
    private readonly ILineItemService _lineItemService;
    private readonly AddressFactory _addressFactory;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CheckoutExpressSecurityAndParityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();

        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _paymentService = fixture.GetService<IPaymentService>();
        _savedPaymentMethodService = fixture.GetService<ISavedPaymentMethodService>();
        _customerService = fixture.GetService<ICustomerService>();
        _shippingService = fixture.GetService<IShippingService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _lineItemService = fixture.GetService<ILineItemService>();
        _addressFactory = fixture.GetService<AddressFactory>();
        _httpContextAccessor = fixture.GetService<IHttpContextAccessor>();
    }

    [Fact]
    public async Task ProcessExpressCheckoutAsync_ReplayedStripePaymentIntent_RejectsWithoutPublishingDeferredNotifications()
    {
        // Arrange: create two equal-amount baskets and replay the same pi_xxx TransactionId on Basket B
        const string replayedIntentId = "pi_replayed_express_999";

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "applepay",
                DisplayName = "Apple Pay",
                IntegrationType = PaymentIntegrationType.Widget,
                IsExpressCheckout = true
            }
        ]);
        providerMock
            .Setup(x => x.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExpressCheckoutRequest req, CancellationToken _) =>
                ExpressCheckoutResult.Completed(replayedIntentId, req.Amount));

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));

        var (basketA, sessionA) = await SeedCheckoutBasketAsync("SKU-EXP-A", 40m);
        await PersistBasketAndSessionAsync(basketA, sessionA);

        // Track PublishDeferredInvoiceNotificationsAsync calls via a delegating mock over real _invoiceService
        var deferredPublishCalls = new List<Guid>();
        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.CreateOrderFromBasketAsync(
                It.IsAny<Basket>(),
                It.IsAny<CheckoutSession>(),
                It.IsAny<InvoiceSource?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>(),
                It.IsAny<bool>()))
            .Returns((Basket b, CheckoutSession s, InvoiceSource? src, CancellationToken ct, string? po, bool suppress) =>
                _invoiceService.CreateOrderFromBasketAsync(b, s, src, ct, po, suppress));
        invoiceServiceMock
            .Setup(x => x.PublishDeferredInvoiceNotificationsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, CancellationToken>((id, _) => deferredPublishCalls.Add(id))
            .Returns((Guid id, CancellationToken ct) => _invoiceService.PublishDeferredInvoiceNotificationsAsync(id, ct));

        var expressService = CreateExpressService(invoiceService: invoiceServiceMock.Object);

        var requestA = new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = replayedIntentId,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = sessionA.BillingAddress.Email!,
                FullName = sessionA.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(sessionA.ShippingAddress),
                BillingAddress = MapToExpressAddress(sessionA.BillingAddress)
            }
        };

        // Act 1: legitimate express checkout succeeds for Basket A / Invoice A
        var firstResult = await expressService.ProcessExpressCheckoutAsync(requestA);
        var firstDto = firstResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        firstDto.Success.ShouldBeTrue();
        firstDto.InvoiceId.ShouldNotBeNull();
        deferredPublishCalls.ShouldBe([firstDto.InvoiceId.Value]);

        // Clear recorded calls before replaying on Basket B
        deferredPublishCalls.Clear();
        _fixture.MockHttpContext.ClearSession();

        var (basketB, sessionB) = await SeedCheckoutBasketAsync("SKU-EXP-B", 40m);
        await PersistBasketAndSessionAsync(basketB, sessionB);

        var requestB = new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = replayedIntentId,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = sessionB.BillingAddress.Email!,
                FullName = sessionB.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(sessionB.ShippingAddress),
                BillingAddress = MapToExpressAddress(sessionB.BillingAddress)
            }
        };

        // Act 2: replay same PaymentIntent ID against Basket B
        var secondResult = await expressService.ProcessExpressCheckoutAsync(requestB);
        var secondDto = secondResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();

        // Assert: must fail closed and NOT publish deferred order notifications for Invoice B
        secondDto.Success.ShouldBeFalse();
        deferredPublishCalls.ShouldBeEmpty();

        // Invoice B has zero payments recorded against it
        _fixture.DbContext.ChangeTracker.Clear();
        var paymentsForA = await _fixture.DbContext.Payments.Where(p => p.InvoiceId == firstDto.InvoiceId.Value).ToListAsync();
        paymentsForA.Count.ShouldBe(1);
        var allInvoices = await _fixture.DbContext.Invoices.ToListAsync();
        allInvoices.Count.ShouldBe(2);
        var invoiceB = allInvoices.Single(i => i.Id != firstDto.InvoiceId.Value);
        var paymentsForB = await _fixture.DbContext.Payments.Where(p => p.InvoiceId == invoiceB.Id).ToListAsync();
        paymentsForB.ShouldBeEmpty();
    }

    [Fact]
    public async Task ExpressCheckoutConfig_And_BuildFromBasket_MatchCreateExpressPaymentIntent_WithRatesIncludeTaxMultiCurrency()
    {
        // Arrange: Store currency USD, presentment currency EUR (rate 1 EUR = 1.25 USD),
        // taxable product ($100 @ 20% VAT) + tax-inclusive shipping option ($12 with RatesIncludeTax = true)
        const string storeCurrency = "USD";
        const string presentmentCurrency = "EUR";
        const decimal eurToUsdRate = 1.25m;

        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard 20%", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");

        // Shipping option whose provider reports RatesIncludeTax = true
        dataBuilder.CreateShippingOption("Tax-Inclusive Express", warehouse, fixedCost: 12m);

        var productRoot = dataBuilder.CreateProductRoot("Taxable Widget", taxGroup);
        var product = dataBuilder.CreateProduct("Taxable Widget", productRoot, price: 100m);
        product.Sku = "SKU-FIN03-1";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Configure basket calculation service so the shipping provider reports RatesIncludeTax = true
        var basketCalculationMock = new Mock<IBasketCalculationService>();
        basketCalculationMock
            .Setup(x => x.DoesShippingProviderIncludeTaxAsync(
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, bool>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Configure shipping tax as 20% fixed rate for GB so omitting TaxableShippingAmountOverride visibly inflates tax!
        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        taxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        // Configure multi-currency storefront context (EUR display on USD store)
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(
                CurrencyCode: presentmentCurrency,
                CurrencySymbol: "€",
                DecimalPlaces: 2,
                ExchangeRate: 1m / eurToUsdRate,
                StoreCurrencyCode: storeCurrency,
                DisplayPricesIncTax: false,
                TaxCountryCode: "GB",
                TaxRegionCode: null,
                IsShippingTaxable: true,
                ShippingTaxRate: 20m));
        storefrontContextMock
            .Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext(
                CurrencyCode: presentmentCurrency,
                CurrencySymbol: "€",
                DecimalPlaces: 2,
                ExchangeRate: 1m / eurToUsdRate,
                StoreCurrencyCode: storeCurrency));

        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync(presentmentCurrency, storeCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(eurToUsdRate, DateTime.UtcNow, "test"));

        // Capture PaymentRequest.Amount passed to Stripe CreatePaymentSessionAsync
        decimal capturedIntentAmount = -1m;
        var expressProviderMock = new Mock<IPaymentProvider>();
        expressProviderMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe"
        });
        expressProviderMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "applepay",
                DisplayName = "Apple Pay",
                IntegrationType = PaymentIntegrationType.Widget,
                IsExpressCheckout = true
            }
        ]);
        expressProviderMock
            .Setup(x => x.GetExpressCheckoutClientConfigAsync("applepay", It.IsAny<decimal>(), presentmentCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExpressCheckoutClientConfig
            {
                ProviderAlias = "stripe",
                MethodAlias = "applepay",
                IsAvailable = true,
                MethodType = "ApplePay"
            });
        expressProviderMock
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentRequest, CancellationToken>((req, _) => capturedIntentAmount = req.Amount)
            .ReturnsAsync(PaymentSessionResult.Widget(
                providerAlias: "stripe",
                methodAlias: "applepay",
                adapterUrl: "/adapter.js",
                jsSdkUrl: "https://js.stripe.com/v3/",
                clientToken: "pi_secret_fin03",
                sessionId: "pi_fin03"));

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetExpressCheckoutMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PaymentMethodDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    DisplayName = "Apple Pay",
                    MethodType = "ApplePay",
                    IsExpressCheckout = true
                }
            ]);
        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(expressProviderMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));

        // Build basket with store currency USD initially (triggers EnsureBasketCurrencyAsync switch to EUR!)
        var basket = _checkoutService.CreateBasket(storeCurrency);
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
        var shippingAddress = _addressFactory.CreateCountryOnly("GB");
        basket.ShippingAddress = shippingAddress;

        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
        _fixture.MockHttpContext.HttpContext.Request.Scheme = "https";
        _fixture.MockHttpContext.HttpContext.Request.Host = new HostString("store.example.test");

        var expressService = CreateExpressService(
            basketCalculationService: basketCalculationMock.Object,
            storefrontContext: storefrontContextMock.Object,
            exchangeRateCache: exchangeRateCacheMock.Object,
            taxProviderManager: taxProviderManagerMock.Object,
            storeCurrencyCode: storeCurrency);

        // Act 1: Initial express config (GetExpressCheckoutConfigAsync)
        var initialConfig = await expressService.GetExpressCheckoutConfigAsync();

        // Act 2: Express PaymentIntent creation (CreateExpressPaymentIntentAsync)
        var intentResult = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            CountryCode = "GB"
        });
        var intentDto = intentResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
        intentDto.Success.ShouldBeTrue();

        // Act 3: BuildExpressConfigFromBasketAsync using basket that has TaxableShipping = 0
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 12m,
            TaxableShippingAmountOverride = 0m
        });
        var fromBasketConfig = await expressService.BuildExpressConfigFromBasketAsync(basket);

        // Assert:
        // Product $100 / 1.25 = €80.00; 20% product tax = €16.00; Tax-inclusive shipping $12 / 1.25 = €9.60 (0% extra shipping tax!)
        // Expected Total = €80.00 + €16.00 + €9.60 = €105.60 (NOT €107.52 if shipping were taxed!)
        capturedIntentAmount.ShouldBe(105.60m);
        initialConfig.Currency.ShouldBe(presentmentCurrency);
        initialConfig.Tax.ShouldBe(16.00m);
        initialConfig.Amount.ShouldBe(capturedIntentAmount);

        fromBasketConfig.Currency.ShouldBe(presentmentCurrency);
        fromBasketConfig.Tax.ShouldBe(initialConfig.Tax);
        fromBasketConfig.Amount.ShouldBe(capturedIntentAmount);
    }

    [Fact]
    public async Task ProcessDirectPaymentAsync_ForwardsIdempotencyKeyToPaymentService()
    {
        // Arrange
        const string expectedKey = "direct-form-idem-key-123";
        string? capturedKey = null;

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "manual",
            DisplayName = "Manual"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "purchaseorder",
                DisplayName = "Purchase Order",
                IntegrationType = PaymentIntegrationType.DirectForm,
                ShowInCheckoutByDefault = true
            }
        ]);
        providerMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessPaymentRequest, CancellationToken>((req, _) => capturedKey = req.IdempotencyKey)
            .ReturnsAsync(new PaymentResult
            {
                Success = true,
                SkipPaymentRecording = true
            });

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("manual", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "manual",
                DisplayName = "Manual",
                IsEnabled = true
            }));

        var (basket, session) = await SeedCheckoutBasketAsync("SKU-DIRECT-1", 30m);
        await PersistBasketAndSessionAsync(basket, session);

        var orchestration = CreateOrchestrationService();

        // Act
        var result = await orchestration.ProcessDirectPaymentAsync(new ProcessDirectPaymentDto
        {
            ProviderAlias = "manual",
            MethodAlias = "purchaseorder",
            FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = "PO-42" },
            IdempotencyKey = expectedKey
        });

        // Assert
        var dto = result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        dto.Success.ShouldBeTrue();
        capturedKey.ShouldBe(expectedKey);
    }

    private CheckoutExpressPaymentService CreateExpressService(
        IInvoiceService? invoiceService = null,
        IBasketCalculationService? basketCalculationService = null,
        IStorefrontContextService? storefrontContext = null,
        IExchangeRateCache? exchangeRateCache = null,
        ITaxProviderManager? taxProviderManager = null,
        string storeCurrencyCode = "USD")
    {
        var guardService = CreateGuardService();
        return new CheckoutExpressPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            invoiceService ?? _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            basketCalculationService ?? _fixture.GetService<IBasketCalculationService>(),
            _customerService,
            storefrontContext ?? _fixture.GetService<IStorefrontContextService>(),
            _currencyService,
            exchangeRateCache ?? _fixture.GetService<IExchangeRateCache>(),
            new Mock<IMemberManager>().Object,
            _addressFactory,
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<LineItemFactory>(),
            guardService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = storeCurrencyCode }),
            _httpContextAccessor,
            new Mock<ILogger<CheckoutExpressPaymentService>>().Object,
            storeSettingsService: null,
            lineItemService: _lineItemService,
            taxProviderManager: taxProviderManager);
    }

    private CheckoutPaymentsOrchestrationService CreateOrchestrationService()
    {
        var memberManager = new Mock<IMemberManager>().Object;
        var guardService = CreateGuardService(memberManager);
        var expressService = CreateExpressService();
        var savedService = new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _customerService,
            memberManager,
            guardService,
            new Mock<ILogger<CheckoutSavedPaymentService>>().Object);

        return new CheckoutPaymentsOrchestrationService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            _customerService,
            _fixture.GetService<IStorefrontContextService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            memberManager,
            _httpContextAccessor,
            guardService,
            expressService,
            savedService,
            new Mock<ILogger<CheckoutPaymentsOrchestrationService>>().Object);
    }

    private CheckoutPaymentGuardService CreateGuardService(IMemberManager? memberManager = null) =>
        new(
            _paymentService,
            _checkoutService,
            _checkoutSessionService,
            _customerService,
            _fixture.GetService<IPostPurchaseUpsellService>(),
            new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []),
            memberManager ?? new Mock<IMemberManager>().Object,
            _httpContextAccessor,
            new Mock<ILogger<CheckoutPaymentGuardService>>().Object);

    private async Task<(Basket Basket, CheckoutSession Session)> SeedCheckoutBasketAsync(string sku, decimal price)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("No Tax", 0m);
        var warehouse = dataBuilder.CreateWarehouse($"WH-{sku}", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        var shippingOption = dataBuilder.CreateShippingOption($"Standard-{sku}", warehouse, fixedCost: 5m);
        var productRoot = dataBuilder.CreateProductRoot($"Product-{sku}", taxGroup);
        var product = dataBuilder.CreateProduct($"Product-{sku}", productRoot, price: price);
        product.Sku = sku;
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");

        var billingAddress = dataBuilder.CreateTestAddress(
            email: "express@example.com",
            countryCode: "GB",
            firstName: "Express",
            lastName: "Tester");
        var shippingAddress = dataBuilder.CreateTestAddress(
            email: "express@example.com",
            countryCode: "GB",
            firstName: "Express",
            lastName: "Tester");

        basket.BillingAddress = billingAddress;
        basket.ShippingAddress = shippingAddress;

        var shippingResult = await _shippingService.GetShippingOptionsForBasket(
            new GetShippingOptionsParameters
            {
                Basket = basket,
                ShippingAddress = shippingAddress
            });
        var group = shippingResult.WarehouseGroups.First();
        var selected = group.AvailableShippingOptions.First();

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = billingAddress,
            ShippingAddress = shippingAddress,
            ShippingSameAsBilling = true,
            CurrentStep = CheckoutStep.Payment,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [group.GroupId] = SelectionKeyExtensions.ForShippingOption(selected.ShippingOptionId)
            }
        };

        return (basket, session);
    }

    private async Task PersistBasketAndSessionAsync(Basket basket, CheckoutSession session)
    {
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        await _checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = session.BillingAddress,
            Shipping = session.ShippingAddress,
            SameAsBilling = session.ShippingSameAsBilling
        });
        await _checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = basket.Id,
            Selections = session.SelectedShippingOptions
        });
        await _checkoutSessionService.SetCurrentStepAsync(basket.Id, CheckoutStep.Payment);

        _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
    }

    private static ExpressCheckoutAddressDto MapToExpressAddress(Merchello.Core.Locality.Models.Address address) => new()
    {
        AddressOne = address.AddressOne,
        AddressTwo = address.AddressTwo,
        TownCity = address.TownCity,
        CountyState = address.CountyState.RegionCode,
        PostalCode = address.PostalCode,
        CountryCode = address.CountryCode
    };
}
