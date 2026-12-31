using Merchello.Controllers;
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
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Services;
using Merchello.Core.Warehouses.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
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
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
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
public partial class CheckoutExpressSecurityAndParityTests : IClassFixture<ServiceTestFixture>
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

    [Fact]
    public async Task BUG01_MultiCurrencyGrossPricing_ExpressIntentQuoteAndConfig_MatchInvoiceTotal()
    {
        // Store GBP with gross pricing + gross shipping; shopper in EUR at 1 EUR = 0.85 GBP.
        // Product £24.00 gross @ 20% VAT -> €28.24 gross (embedded VAT €4.71).
        // Shipping £6.00 gross @ 20% VAT -> €7.06 gross (embedded VAT €1.18).
        // Expected Total = €35.30 (3530 minor units) — NOT €42.36 from re-adding 20% exclusive tax!
        const string storeCurrency = "GBP";
        const string presentmentCurrency = "EUR";
        const decimal eurToGbpRate = 0.85m;

        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = storeCurrency;
                s.PricesIncludeTax = true;
                s.ShippingPricesIncludeTax = true;
                s.HomeTaxCountryCode = "GB";
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.SetExchangeRate(presentmentCurrency, storeCurrency, eurToGbpRate);
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
                var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
                dataBuilder.AddServiceRegion(warehouse, "GB");
                dataBuilder.CreateShippingOption("Standard UK", warehouse, fixedCost: 6m);

                var productRoot = dataBuilder.CreateProductRoot("Gross Hoodie", taxGroup);
                var product = dataBuilder.CreateProduct("Gross Hoodie", productRoot, price: 24m);
                product.Sku = "SKU-BUG01-GROSS";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                var storefrontContextMock = CreateMultiCurrencyStorefrontContextMock(
                    storeCurrency,
                    presentmentCurrency,
                    "€",
                    eurToGbpRate,
                    taxCountryCode: "GB",
                    isShippingTaxable: true,
                    shippingTaxRate: 20m);

                decimal capturedIntentAmount = -1m;
                const string intentId = "pi_bug01_gross_1";
                var providerMock = CreateStripeExpressParityProviderMock(
                    presentmentCurrency,
                    intentId,
                    amount => capturedIntentAmount = amount,
                    () => capturedIntentAmount);

                var basket = _checkoutService.CreateBasket(storeCurrency);
                var lineItem = _checkoutService.CreateLineItem(product, 1);
                await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
                var address = dataBuilder.CreateTestAddress("gross@example.com", "GB", "Gross", "Shopper");
                basket.BillingAddress = address;
                basket.ShippingAddress = address;

                _fixture.DbContext.Baskets.Add(basket);
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
                _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
                _fixture.MockHttpContext.HttpContext.Request.Scheme = "https";
                _fixture.MockHttpContext.HttpContext.Request.Host = new HostString("store.example.test");

                var expressService = CreateExpressService(
                    storefrontContext: storefrontContextMock.Object,
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    taxProviderManager: _fixture.TaxProviderManagerMock.Object,
                    storeCurrencyCode: storeCurrency,
                    storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
                    taxService: _fixture.GetService<ITaxService>(),
                    taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>());

                var configDto = await expressService.GetExpressCheckoutConfigAsync();
                var quoteResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
                {
                    CountryCode = "GB",
                    PostalCode = "SW1A 1AA",
                    TownCity = "London",
                    ProviderAlias = "stripe"
                });
                var quoteDto = quoteResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();

                var intentResult = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    CountryCode = "GB"
                });
                var intentDto = intentResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
                intentDto.Success.ShouldBeTrue();

                await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = "GB",
                    ShippingAmountOverride = 6m,
                    TaxableShippingAmountOverride = 6m
                });
                var fromBasketConfig = await expressService.BuildExpressConfigFromBasketAsync(basket);

                var processResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    PaymentToken = intentId,
                    CustomerData = new ExpressCheckoutCustomerDataDto
                    {
                        Email = address.Email!,
                        FullName = address.Name,
                        ShippingAddress = MapToExpressAddress(address),
                        BillingAddress = MapToExpressAddress(address)
                    }
                });
                var processDto = processResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();

                // Assert exact parity across config, quote, intent, and finalized invoice
                capturedIntentAmount.ShouldBe(35.30m);
                configDto.Amount.ShouldBe(35.30m);
                quoteDto.Success.ShouldBeTrue();
                quoteDto.Total.ShouldBe(35.30m);
                fromBasketConfig.Amount.ShouldBe(35.30m);
                processDto.Success.ShouldBeTrue();
                processDto.InvoiceId.ShouldNotBeNull();

                _fixture.DbContext.ChangeTracker.Clear();
                var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == processDto.InvoiceId.Value);
                invoice.PricesIncludeTax.ShouldBeTrue();
                invoice.Total.ShouldBe(capturedIntentAmount);
                _currencyService.ToMinorUnits(invoice.Total, presentmentCurrency)
                    .ShouldBe(_currencyService.ToMinorUnits(capturedIntentAmount, presentmentCurrency));

                providerMock.Verify(
                    p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()),
                    Times.Once);
            });
    }

    [Fact]
    public async Task BUG01_MultiCurrencyTaxExempt_GrossPricing_StripsHomeVatAndMatchesInvoiceTotal()
    {
        // Store GBP with gross pricing; authenticated B2B tax-exempt customer in EUR (1 EUR = 0.85 GBP).
        // Product £24.00 gross @ 20% VAT -> €28.24 gross -> strip 20% embedded home VAT -> €23.53 net, Tax = €0.00.
        const string storeCurrency = "GBP";
        const string presentmentCurrency = "EUR";
        const decimal eurToGbpRate = 0.85m;

        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = storeCurrency;
                s.PricesIncludeTax = true;
                s.ShippingPricesIncludeTax = false;
                s.HomeTaxCountryCode = "GB";
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.SetExchangeRate(presentmentCurrency, storeCurrency, eurToGbpRate);
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
                var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
                dataBuilder.AddServiceRegion(warehouse, "GB");
                dataBuilder.CreateShippingOption("Free B2B Freight", warehouse, fixedCost: 0m);

                var productRoot = dataBuilder.CreateProductRoot("Wholesale Case", taxGroup);
                var product = dataBuilder.CreateProduct("Wholesale Case", productRoot, price: 24m);
                product.Sku = "SKU-BUG01-EXEMPT";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

                var exemptCustomer = dataBuilder.CreateCustomer("b2b-exempt@example.com", "B2B", "Buyer");
                exemptCustomer.TaxExempt = true;
                exemptCustomer.MemberKey = Guid.NewGuid();

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                var storefrontContextMock = CreateMultiCurrencyStorefrontContextMock(
                    storeCurrency,
                    presentmentCurrency,
                    "€",
                    eurToGbpRate,
                    taxCountryCode: "GB",
                    isShippingTaxable: false,
                    shippingTaxRate: 0m);

                decimal capturedIntentAmount = -1m;
                const string intentId = "pi_bug01_exempt_1";
                CreateStripeExpressParityProviderMock(
                    presentmentCurrency,
                    intentId,
                    amount => capturedIntentAmount = amount,
                    () => capturedIntentAmount);

                var basket = _checkoutService.CreateBasket(storeCurrency);
                basket.CustomerId = exemptCustomer.Id;
                var lineItem = _checkoutService.CreateLineItem(product, 1);
                await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
                var address = dataBuilder.CreateTestAddress(exemptCustomer.Email, "GB", "B2B", "Buyer");
                basket.BillingAddress = address;
                basket.ShippingAddress = address;

                _fixture.DbContext.Baskets.Add(basket);
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
                _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
                _fixture.MockHttpContext.HttpContext.Request.Scheme = "https";
                _fixture.MockHttpContext.HttpContext.Request.Host = new HostString("store.example.test");

                var expressService = CreateExpressService(
                    storefrontContext: storefrontContextMock.Object,
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    taxProviderManager: _fixture.TaxProviderManagerMock.Object,
                    storeCurrencyCode: storeCurrency,
                    storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
                    taxService: _fixture.GetService<ITaxService>(),
                    taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>());

                var quoteResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
                {
                    CountryCode = "GB",
                    PostalCode = "SW1A 1AA",
                    TownCity = "London",
                    ProviderAlias = "stripe"
                });
                var quoteDto = quoteResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();

                var intentResult = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    CountryCode = "GB"
                });
                var intentDto = intentResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
                intentDto.Success.ShouldBeTrue();

                var processResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    PaymentToken = intentId,
                    CustomerData = new ExpressCheckoutCustomerDataDto
                    {
                        Email = exemptCustomer.Email,
                        FullName = "B2B Buyer",
                        ShippingAddress = MapToExpressAddress(address),
                        BillingAddress = MapToExpressAddress(address)
                    }
                });
                var processDto = processResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();

                capturedIntentAmount.ShouldBe(23.53m);
                quoteDto.Total.ShouldBe(23.53m);
                quoteDto.Tax.ShouldBe(0m);
                processDto.Success.ShouldBeTrue();
                processDto.InvoiceId.ShouldNotBeNull();

                _fixture.DbContext.ChangeTracker.Clear();
                var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == processDto.InvoiceId.Value);
                invoice.Tax.ShouldBe(0m);
                invoice.Total.ShouldBe(capturedIntentAmount);
            });
    }

    [Fact]
    public async Task BUG03_MultiCurrencyTaxExempt_GrossShipping_StripsShippingVatAndMatchesInvoiceTotal()
    {
        // Store GBP with gross product + gross shipping pricing (home 20% VAT);
        // authenticated B2B tax-exempt customer in EUR (1 EUR = 0.85 GBP).
        // Product £24.00 gross -> €28.24 gross -> strip 20% home VAT -> €23.53 net.
        // Shipping £12.00 gross -> €14.12 gross -> strip 20% home VAT -> €11.77 net.
        // Expected Tax = €0.00, Total = €35.30 across config, quote, intent, fromBasketConfig, and finalized invoice!
        const string storeCurrency = "GBP";
        const string presentmentCurrency = "EUR";
        const decimal eurToGbpRate = 0.85m;

        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = storeCurrency;
                s.PricesIncludeTax = true;
                s.ShippingPricesIncludeTax = true;
                s.HomeTaxCountryCode = "GB";
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.SetExchangeRate(presentmentCurrency, storeCurrency, eurToGbpRate);
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
                var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
                dataBuilder.AddServiceRegion(warehouse, "GB");
                var shippingOption = dataBuilder.CreateShippingOption("Gross UK Freight", warehouse, fixedCost: 12m);
                _fixture.ShippingQuoteServiceMock
                    .Setup(x => x.GetQuotesAsync(
                        It.IsAny<Basket>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(
                    [
                        new ShippingRateQuote
                        {
                            ProviderKey = "flat-rate",
                            ProviderName = "Flat Rate",
                            ServiceLevels =
                            [
                                new ShippingServiceLevel
                                {
                                    ServiceCode = shippingOption.Id.ToString(),
                                    ServiceName = shippingOption.Name ?? "Gross UK Freight",
                                    TotalCost = 12m,
                                    CurrencyCode = storeCurrency
                                }
                            ]
                        }
                    ]);

                var productRoot = dataBuilder.CreateProductRoot("Wholesale Desk", taxGroup);
                var product = dataBuilder.CreateProduct("Wholesale Desk", productRoot, price: 24m);
                product.Sku = "SKU-BUG03-EXEMPT-SHIP";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

                var exemptCustomer = dataBuilder.CreateCustomer("b2b-gross-ship@example.com", "B2B", "Exempt");
                exemptCustomer.TaxExempt = true;
                exemptCustomer.MemberKey = Guid.NewGuid();

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                var taxService = _fixture.GetService<ITaxService>();
                (await taxService.CreateTaxGroupRate(taxGroup.Id, "GB", null, 20m)).Success.ShouldBeTrue();

                var storefrontContextMock = CreateMultiCurrencyStorefrontContextMock(
                    storeCurrency,
                    presentmentCurrency,
                    "€",
                    eurToGbpRate,
                    taxCountryCode: "GB",
                    isShippingTaxable: true,
                    shippingTaxRate: 20m);

                decimal capturedIntentAmount = -1m;
                const string intentId = "pi_bug03_exempt_ship_1";
                CreateStripeExpressParityProviderMock(
                    presentmentCurrency,
                    intentId,
                    amount => capturedIntentAmount = amount,
                    () => capturedIntentAmount);

                var basket = _checkoutService.CreateBasket(storeCurrency);
                basket.CustomerId = exemptCustomer.Id;
                var lineItem = _checkoutService.CreateLineItem(product, 1);
                await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
                var address = dataBuilder.CreateTestAddress(exemptCustomer.Email, "GB", "B2B", "Exempt");
                basket.BillingAddress = address;
                basket.ShippingAddress = address;

                // Store-currency basket itself must strip both product (£24->£20) and shipping (£12->£10)
                basket.AdjustedSubTotal.ShouldBe(20.00m);
                basket.Shipping.ShouldBe(10.00m);
                basket.Tax.ShouldBe(0m);
                basket.Total.ShouldBe(30.00m);

                _fixture.DbContext.Baskets.Add(basket);
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
                _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
                _fixture.MockHttpContext.HttpContext.Request.Scheme = "https";
                _fixture.MockHttpContext.HttpContext.Request.Host = new HostString("store.example.test");

                var expressService = CreateExpressService(
                    storefrontContext: storefrontContextMock.Object,
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    taxProviderManager: _fixture.TaxProviderManagerMock.Object,
                    storeCurrencyCode: storeCurrency,
                    storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
                    taxService: taxService,
                    taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>());

                var configDto = await expressService.GetExpressCheckoutConfigAsync();
                var quoteResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
                {
                    CountryCode = "GB",
                    PostalCode = "SW1A 1AA",
                    TownCity = "London",
                    ProviderAlias = "stripe"
                });
                var quoteDto = quoteResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();

                var intentResult = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    CountryCode = "GB"
                });
                var intentDto = intentResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
                intentDto.Success.ShouldBeTrue();

                var fromBasketConfig = await expressService.BuildExpressConfigFromBasketAsync(basket);

                var processResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    PaymentToken = intentId,
                    CustomerData = new ExpressCheckoutCustomerDataDto
                    {
                        Email = exemptCustomer.Email,
                        FullName = "B2B Exempt",
                        ShippingAddress = MapToExpressAddress(address),
                        BillingAddress = MapToExpressAddress(address)
                    }
                });
                var processDto = processResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();

                // Assert exact penny parity across all express paths and finalized invoice
                quoteDto.Success.ShouldBeTrue();
                quoteDto.Shipping.ShouldBe(11.77m);
                quoteDto.Tax.ShouldBe(0m);
                quoteDto.Total.ShouldBe(35.30m);
                capturedIntentAmount.ShouldBe(35.30m);
                configDto.Amount.ShouldBe(35.30m);
                fromBasketConfig.Amount.ShouldBe(35.30m);
                processDto.Success.ShouldBeTrue();
                processDto.InvoiceId.ShouldNotBeNull();

                _fixture.DbContext.ChangeTracker.Clear();
                var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == processDto.InvoiceId.Value);
                invoice.AdjustedSubTotal.ShouldBe(23.53m);
                invoice.Tax.ShouldBe(0m);
                invoice.Total.ShouldBe(35.30m);
                invoice.Total.ShouldBe(capturedIntentAmount);
            });
    }

    [Fact]
    public async Task BUG01_MultiCurrencyNonDefaultRoundingMode_UnitRounding_ExpressIntentMatchesInvoiceTotal()
    {
        // Store USD with OrderRoundingMode.Unit; shopper in EUR (1 EUR = 1.25 USD).
        // 3 units @ $12.55 -> €10.04 each, 7.5% tax:
        // Unit rounding: Round(10.04 * 0.075) * 3 = 0.75 * 3 = €2.25 -> Total €32.37
        // (Default line rounding would produce Round(30.12 * 0.075) = €2.26 -> Total €32.38, causing amount_mismatch!)
        const string storeCurrency = "USD";
        const string presentmentCurrency = "EUR";
        const decimal eurToUsdRate = 1.25m;

        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = storeCurrency;
                s.PricesIncludeTax = false;
                s.ShippingPricesIncludeTax = false;
                s.OrderRoundingMode = OrderRoundingMode.Unit;
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.SetExchangeRate(presentmentCurrency, storeCurrency, eurToUsdRate);
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("Special 7.5%", 7.5m);
                var warehouse = dataBuilder.CreateWarehouse("US Main", "GB");
                dataBuilder.AddServiceRegion(warehouse, "GB");
                dataBuilder.CreateShippingOption("Free Shipping", warehouse, fixedCost: 0m);

                var productRoot = dataBuilder.CreateProductRoot("Precision Bolt", taxGroup);
                var product = dataBuilder.CreateProduct("Precision Bolt", productRoot, price: 12.55m);
                product.Sku = "SKU-BUG01-UNITROUND";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 20);

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                var storefrontContextMock = CreateMultiCurrencyStorefrontContextMock(
                    storeCurrency,
                    presentmentCurrency,
                    "€",
                    eurToUsdRate,
                    taxCountryCode: "GB",
                    isShippingTaxable: false,
                    shippingTaxRate: 0m);

                decimal capturedIntentAmount = -1m;
                const string intentId = "pi_bug01_unit_round_1";
                CreateStripeExpressParityProviderMock(
                    presentmentCurrency,
                    intentId,
                    amount => capturedIntentAmount = amount,
                    () => capturedIntentAmount);

                var basket = _checkoutService.CreateBasket(storeCurrency);
                var lineItem = _checkoutService.CreateLineItem(product, 3);
                await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
                var address = dataBuilder.CreateTestAddress("rounding@example.com", "GB", "Round", "Tester");
                basket.BillingAddress = address;
                basket.ShippingAddress = address;

                _fixture.DbContext.Baskets.Add(basket);
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
                _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
                _fixture.MockHttpContext.HttpContext.Request.Scheme = "https";
                _fixture.MockHttpContext.HttpContext.Request.Host = new HostString("store.example.test");

                var expressService = CreateExpressService(
                    storefrontContext: storefrontContextMock.Object,
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    taxProviderManager: _fixture.TaxProviderManagerMock.Object,
                    storeCurrencyCode: storeCurrency,
                    storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
                    taxService: _fixture.GetService<ITaxService>(),
                    taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>());

                var intentResult = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    CountryCode = "GB"
                });
                var intentDto = intentResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
                intentDto.Success.ShouldBeTrue();

                var processResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    PaymentToken = intentId,
                    CustomerData = new ExpressCheckoutCustomerDataDto
                    {
                        Email = address.Email!,
                        FullName = address.Name,
                        ShippingAddress = MapToExpressAddress(address),
                        BillingAddress = MapToExpressAddress(address)
                    }
                });
                var processDto = processResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();

                capturedIntentAmount.ShouldBe(32.37m);
                processDto.Success.ShouldBeTrue();
                processDto.InvoiceId.ShouldNotBeNull();

                _fixture.DbContext.ChangeTracker.Clear();
                var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == processDto.InvoiceId.Value);
                invoice.Tax.ShouldBe(2.25m);
                invoice.Total.ShouldBe(32.37m);
                invoice.Total.ShouldBe(capturedIntentAmount);
            });
    }

    [Fact]
    public async Task BUG01_ProcessExpressCheckout_AmountMismatch_CompensatesUnrecordedIntent_AndSkipsAlreadyRecordedReplay()
    {
        // Case 1: Captured Stripe PaymentIntent fails with amount_mismatch -> Void fails -> Refund succeeds
        const string capturedMismatchIntent = "pi_mismatch_captured_1";
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsRefunds = true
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
            .ReturnsAsync(ExpressCheckoutResult.Failed(
                "PaymentIntent amount does not match checkout total.",
                errorCode: "amount_mismatch"));
        providerMock
            .Setup(x => x.VoidPaymentAsync(capturedMismatchIntent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentVoidResult.Failure("You cannot cancel this PaymentIntent because it has a status of succeeded."));
        RefundRequest? capturedRefundRequest = null;
        providerMock
            .Setup(x => x.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RefundRequest, CancellationToken>((req, _) => capturedRefundRequest = req)
            .ReturnsAsync(RefundResult.Successful("re_comp_1", 45m));

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));

        var (basket1, session1) = await SeedCheckoutBasketAsync("SKU-COMP-1", 40m);
        await PersistBasketAndSessionAsync(basket1, session1);
        await _checkoutSessionService.SaveActiveExpressOrderAsync(basket1.Id, capturedMismatchIntent, "stripe");

        var expressService = CreateExpressService();
        var mismatchResult1 = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = capturedMismatchIntent,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session1.BillingAddress.Email!,
                FullName = session1.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session1.ShippingAddress),
                BillingAddress = MapToExpressAddress(session1.BillingAddress)
            }
        });
        var mismatchDto1 = mismatchResult1.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        mismatchDto1.Success.ShouldBeFalse();
        mismatchDto1.ErrorCode.ShouldBe("amount_mismatch");
        providerMock.Verify(x => x.VoidPaymentAsync(capturedMismatchIntent, It.IsAny<CancellationToken>()), Times.Once);
        capturedRefundRequest.ShouldNotBeNull();
        capturedRefundRequest.TransactionId.ShouldBe(capturedMismatchIntent);
        capturedRefundRequest.Amount.ShouldBeNull();
        capturedRefundRequest.IdempotencyKey.ShouldBe($"express_comp_{capturedMismatchIntent}");

        // Case 2: Uncaptured (authorized) Stripe PaymentIntent fails with amount_mismatch -> Void succeeds, Refund is NOT called
        const string authMismatchIntent = "pi_mismatch_auth_2";
        await _checkoutSessionService.SaveActiveExpressOrderAsync(basket1.Id, authMismatchIntent, "stripe");
        providerMock.Invocations.Clear();
        providerMock
            .Setup(x => x.VoidPaymentAsync(authMismatchIntent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentVoidResult.Successful(authMismatchIntent));

        var mismatchResult2 = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = authMismatchIntent,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session1.BillingAddress.Email!,
                FullName = session1.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session1.ShippingAddress),
                BillingAddress = MapToExpressAddress(session1.BillingAddress)
            }
        });
        mismatchResult2.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>().Success.ShouldBeFalse();
        providerMock.Verify(x => x.VoidPaymentAsync(authMismatchIntent, It.IsAny<CancellationToken>()), Times.Once);
        providerMock.Verify(x => x.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        // Case 3: Replayed PaymentIntent already recorded on another invoice MUST NOT be voided or refunded
        const string recordedIntent = "pi_already_recorded_3";
        await _checkoutSessionService.SaveActiveExpressOrderAsync(basket1.Id, recordedIntent, "stripe");
        var existingInvoice = _fixture.CreateDataBuilder().CreateInvoice(total: 45m);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var recordExisting = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = existingInvoice.Id,
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            MethodDisplayName = "Apple Pay",
            Amount = 45m,
            CurrencyCode = existingInvoice.CurrencyCode,
            TransactionId = recordedIntent
        });
        recordExisting.Success.ShouldBeTrue();

        providerMock.Invocations.Clear();
        var mismatchResult3 = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = recordedIntent,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session1.BillingAddress.Email!,
                FullName = session1.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session1.ShippingAddress),
                BillingAddress = MapToExpressAddress(session1.BillingAddress)
            }
        });
        mismatchResult3.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>().Success.ShouldBeFalse();
        providerMock.Verify(x => x.VoidPaymentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        providerMock.Verify(x => x.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S05_01_ExternalTaxProvider_CrossBorderDynamicVat_StripsHomeVatAndAddsDestinationShippingVat()
    {
        // UK gross store (GBP, 20% home VAT on both products and shipping) selling in EUR (1 EUR = 0.80 GBP)
        // to DE (19% destination VAT) via an external tax provider with EnableCrossBorderDynamicVat = true.
        // Product £120.00 -> €150.00 gross -> €125.00 net + €23.75 DE VAT = €148.75.
        // Shipping £12.00 -> €15.00 gross -> €12.50 net + €2.38 DE VAT = €14.88.
        // Expected Total = €163.63, Tax = €26.13.
        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = "GBP";
                s.PricesIncludeTax = true;
                s.ShippingPricesIncludeTax = true;
                s.EnableCrossBorderDynamicVat = true;
                s.HomeTaxCountryCode = "GB";
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.SetExchangeRate("EUR", "GBP", 0.80m);
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("DE", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(19m));

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
                _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
                _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "DE", TaxPercentage = 19m });
                var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
                dataBuilder.AddServiceRegion(warehouse, "DE");
                dataBuilder.CreateShippingOption("EU Express", warehouse, fixedCost: 12m);

                var productRoot = dataBuilder.CreateProductRoot("Cross-Border Lamp", taxGroup);
                var product = dataBuilder.CreateProduct("Cross-Border Lamp", productRoot, price: 120m);
                product.Sku = "SKU-S05-01-DE";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                TaxOrchestrationRequest? capturedRequest = null;
                var taxOrchMock = new Mock<ITaxOrchestrationService>();
                taxOrchMock
                    .Setup(x => x.CalculateAsync(It.IsAny<TaxOrchestrationRequest>(), It.IsAny<CancellationToken>()))
                    .Callback<TaxOrchestrationRequest, CancellationToken>((req, _) => capturedRequest = req)
                    .ReturnsAsync((TaxOrchestrationRequest req, CancellationToken _) =>
                    {
                        var lineNet = req.LineItems.Sum(li => li.Amount * li.Quantity);
                        var lineTax = Math.Round(lineNet * 0.19m, 2, MidpointRounding.AwayFromZero);
                        var shipTax = Math.Round(req.ShippingAmount * 0.19m, 2, MidpointRounding.AwayFromZero);
                        return TaxOrchestrationResult.Provider(
                            "avalara",
                            TaxCalculationResult.Successful(
                                totalTax: lineTax + shipTax,
                                lineResults: req.LineItems.Select(li => new LineTaxResult
                                {
                                    Sku = li.Sku,
                                    TaxRate = 19m,
                                    TaxAmount = Math.Round(li.Amount * li.Quantity * 0.19m, 2, MidpointRounding.AwayFromZero),
                                    IsTaxable = li.IsTaxable
                                }).ToList(),
                                shippingTax: shipTax,
                                isEstimated: false));
                    });

                var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
                storeSettingsMock
                    .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new MerchelloStoreRuntimeSettings
                    {
                        Merchello = new MerchelloSettings
                        {
                            StoreCurrencyCode = "GBP",
                            PricesIncludeTax = true,
                            ShippingPricesIncludeTax = true,
                            EnableCrossBorderDynamicVat = true,
                            HomeTaxCountryCode = "GB",
                            DefaultShippingCountry = "GB"
                        }
                    });

                var storefrontContextMock = CreateMultiCurrencyStorefrontContextMock(
                    storeCurrency: "GBP",
                    presentmentCurrency: "EUR",
                    presentmentSymbol: "€",
                    presentmentToStoreRate: 0.80m,
                    taxCountryCode: "DE",
                    isShippingTaxable: true,
                    shippingTaxRate: 19m);

                var basket = _checkoutService.CreateBasket("GBP");
                var lineItem = _checkoutService.CreateLineItem(product, 1);
                await _checkoutService.AddToBasketAsync(basket, lineItem, "DE");
                var address = dataBuilder.CreateTestAddress("de-buyer@example.com", "DE", "Max", "Mustermann");
                basket.BillingAddress = address;
                basket.ShippingAddress = address;

                _fixture.DbContext.Baskets.Add(basket);
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
                _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;

                var expressService = CreateExpressService(
                    storefrontContext: storefrontContextMock.Object,
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    taxProviderManager: _fixture.TaxProviderManagerMock.Object,
                    storeCurrencyCode: "GBP",
                    storeSettingsService: storeSettingsMock.Object,
                    taxService: _fixture.GetService<ITaxService>(),
                    taxOrchestrationService: taxOrchMock.Object);

                var quoteResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
                {
                    CountryCode = "DE",
                    PostalCode = "10115",
                    TownCity = "Berlin",
                    ProviderAlias = "stripe"
                });

                quoteResult.StatusCode.ShouldBe(StatusCodes.Status200OK);
                var quoteDto = quoteResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
                quoteDto.Success.ShouldBeTrue(quoteDto.ErrorMessage);
                quoteDto.IsShippable.ShouldBeTrue(quoteDto.ErrorMessage);

                // External tax provider must receive stripped ex-VAT net amounts in EUR with inclusive flags off
                capturedRequest.ShouldNotBeNull();
                capturedRequest!.PricesIncludeTax.ShouldBeFalse();
                capturedRequest.ShippingPricesIncludeTax.ShouldBeFalse();
                capturedRequest.LineItems.ShouldHaveSingleItem().Amount.ShouldBe(125.00m);
                capturedRequest.ShippingAmount.ShouldBe(12.50m);

                // Express total must include DE 19% product VAT (€23.75) AND DE 19% shipping VAT (€2.38)
                quoteDto.Tax.ShouldBe(26.13m);
                quoteDto.Total.ShouldBe(163.63m);
            });
    }

    [Fact]
    public async Task S14_07_CentralizedTax_CrossBorderDynamicVat_QuoteIntentProcessAndInvoiceParity()
    {
        // Home DE (19% VAT), Destination AT (20% VAT), gross store EUR with EnableCrossBorderDynamicVat = true.
        // Product €119.00 gross @ 19% -> €100.00 net -> €120.00 gross @ 20% AT VAT (€20.00 VAT).
        // Shipping €11.90 gross @ 19% -> €10.00 net -> €12.00 gross @ 20% AT VAT (€2.00 VAT).
        // Expected Tax = €22.00, Total = €132.00 across Quote, Gateway PaymentIntent, and Persisted Invoice!
        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = "EUR";
                s.PricesIncludeTax = true;
                s.ShippingPricesIncludeTax = true;
                s.EnableCrossBorderDynamicVat = true;
                s.HomeTaxCountryCode = "DE";
                s.DefaultShippingCountry = "DE";
            },
            async () =>
            {
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("DE", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(19m));
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("AT", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("EU Standard VAT", 19m);
                _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "DE", TaxPercentage = 19m });
                _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "AT", TaxPercentage = 20m });
                var warehouse = dataBuilder.CreateWarehouse("Berlin Main", "DE");
                dataBuilder.AddServiceRegion(warehouse, "DE");
                dataBuilder.AddServiceRegion(warehouse, "AT");
                dataBuilder.CreateShippingOption("EU Standard", warehouse, fixedCost: 11.90m);

                var productRoot = dataBuilder.CreateProductRoot("Alpine Pack", taxGroup);
                var product = dataBuilder.CreateProduct("Alpine Pack", productRoot, price: 119.00m);
                product.Sku = "SKU-S14-07-DE-AT";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                var storefrontContextMock = CreateMultiCurrencyStorefrontContextMock(
                    storeCurrency: "EUR",
                    presentmentCurrency: "EUR",
                    presentmentSymbol: "€",
                    presentmentToStoreRate: 1m,
                    taxCountryCode: "AT",
                    isShippingTaxable: true,
                    shippingTaxRate: 20m);

                decimal capturedIntentAmount = -1m;
                const string intentId = "pi_s14_07_dynamic_vat_at";
                CreateStripeExpressParityProviderMock(
                    "EUR",
                    intentId,
                    amount => capturedIntentAmount = amount,
                    () => capturedIntentAmount);

                var basket = _checkoutService.CreateBasket("EUR");
                var lineItem = _checkoutService.CreateLineItem(product, 1);
                await _checkoutService.AddToBasketAsync(basket, lineItem, "AT");
                var address = dataBuilder.CreateTestAddress("at-buyer@example.at", "AT", "Anna", "Austria");
                basket.BillingAddress = address;
                basket.ShippingAddress = address;

                _fixture.DbContext.Baskets.Add(basket);
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
                _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
                _fixture.MockHttpContext.HttpContext.Request.Scheme = "https";
                _fixture.MockHttpContext.HttpContext.Request.Host = new HostString("store.example.test");

                var expressService = CreateExpressService(
                    storefrontContext: storefrontContextMock.Object,
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    taxProviderManager: _fixture.TaxProviderManagerMock.Object,
                    storeCurrencyCode: "EUR",
                    storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
                    taxService: _fixture.GetService<ITaxService>(),
                    taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>());

                var quoteResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
                {
                    CountryCode = "AT",
                    PostalCode = "1010",
                    TownCity = "Vienna",
                    ProviderAlias = "stripe"
                });
                quoteResult.StatusCode.ShouldBe(StatusCodes.Status200OK);
                var quoteDto = quoteResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
                quoteDto.Success.ShouldBeTrue(quoteDto.ErrorMessage);
                quoteDto.Tax.ShouldBe(22.00m);
                quoteDto.Total.ShouldBe(132.00m);

                var intentResult = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    CountryCode = "AT"
                });
                var intentDto = intentResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
                intentDto.Success.ShouldBeTrue(intentDto.ErrorMessage);
                capturedIntentAmount.ShouldBe(132.00m);

                var processResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    PaymentToken = intentId,
                    CustomerData = new ExpressCheckoutCustomerDataDto
                    {
                        Email = address.Email!,
                        FullName = "Anna Austria",
                        ShippingAddress = MapToExpressAddress(address),
                        BillingAddress = MapToExpressAddress(address)
                    }
                });
                var processDto = processResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
                processDto.Success.ShouldBeTrue(processDto.ErrorMessage);
                processDto.InvoiceId.ShouldNotBeNull();

                _fixture.DbContext.ChangeTracker.Clear();
                var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == processDto.InvoiceId.Value);
                invoice.Tax.ShouldBe(22.00m);
                invoice.Total.ShouldBe(132.00m);
                invoice.Total.ShouldBe(capturedIntentAmount);
            });
    }

    private async Task WithStoreSettingsAsync(Action<MerchelloSettings> configure, Func<Task> action)
    {
        var s = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var prevCurrency = s.StoreCurrencyCode;
        var prevPricesIncTax = s.PricesIncludeTax;
        var prevShipIncTax = s.ShippingPricesIncludeTax;
        var prevDynamicVat = s.EnableCrossBorderDynamicVat;
        var prevRounding = s.OrderRoundingMode;
        var prevHomeTaxCountry = s.HomeTaxCountryCode;
        var prevDefaultShippingCountry = s.DefaultShippingCountry;
        try
        {
            configure(s);
            await action();
        }
        finally
        {
            s.StoreCurrencyCode = prevCurrency;
            s.PricesIncludeTax = prevPricesIncTax;
            s.ShippingPricesIncludeTax = prevShipIncTax;
            s.EnableCrossBorderDynamicVat = prevDynamicVat;
            s.OrderRoundingMode = prevRounding;
            s.HomeTaxCountryCode = prevHomeTaxCountry;
            s.DefaultShippingCountry = prevDefaultShippingCountry;
        }
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("EUR")]
    public async Task ExpressWallet_ChargesTheQuotedTotal_ForADraftOrder(string quoteCurrency)
    {
        const string storeCurrency = "USD";
        const decimal eurToUsdRate = 1.25m;
        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = storeCurrency;
                s.PricesIncludeTax = false;
                s.ShippingPricesIncludeTax = false;
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.SetExchangeRate("EUR", storeCurrency, eurToUsdRate);
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());
                var data = _fixture.CreateDataBuilder();
                var warehouse = data.CreateWarehouse("Quotes", "GB");
                data.AddServiceRegion(warehouse, "GB");
                data.CreateShippingOption("Standard", warehouse, fixedCost: 5m); // The quote says 12.34
                var taxGroup = data.CreateTaxGroup("Standard", 20m);
                var root = data.CreateProductRoot("Machine", taxGroup);
                var product = data.CreateProduct("Machine", root, price: 1500m);
                data.AddWarehouseToProductRoot(root, warehouse);
                data.CreateProductWarehouse(product, warehouse, stock: 20);
                await data.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                (await _fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
                {
                    Name = "Automatic 10%", Category = DiscountCategory.AmountOffOrder, Method = DiscountMethod.Automatic,
                    ValueType = DiscountValueType.Percentage, Value = 10m, StartsAt = DateTime.UtcNow.AddDays(-1)
                })).Success.ShouldBeTrue();

                var drafts = _fixture.GetService<IDraftOrderService>();
                var address = data.CreateTestAddress("quote@example.com", "GB", "Quote", "Tester");
                var draft = (await drafts.CreateAsync(new CreateDraftOrderDto
                {
                    CustomerEmail = address.Email,
                    CurrencyCode = quoteCurrency,
                    BillingAddress = new AddressDto
                    {
                        Name = address.Name, AddressOne = address.AddressOne, TownCity = address.TownCity, PostalCode = address.PostalCode,
                        CountryCode = "GB", Email = address.Email
                    },
                    ShippingAmount = 12.34m,
                    DiscountAmount = 100m,
                    LineItems =
                    [
                        new CreateDraftOrderLineItemDto
                        {
                            ProductId = product.Id, WarehouseId = warehouse.Id, Name = "Machine", Quantity = 1, UnitPrice = 1000.05m, TaxGroupId = taxGroup.Id
                        }
                    ]
                })).ResultObject.ShouldNotBeNull();
                var link = await drafts.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters { DraftOrderId = draft.Id, BaseOriginUrl = "https://store.example.test" });
                var controller = new DraftOrderCheckoutController(
                    drafts, _checkoutService, _checkoutSessionService, _fixture.GetService<LineItemFactory>(), _currencyService,
                    Options.Create(new MerchelloSettings { StoreCurrencyCode = storeCurrency, EnableCheckout = true }),
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    invoiceService: _invoiceService)
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                };
                (await controller.StartDraftCheckout(link.ResultObject!.Token)).ShouldBeOfType<OkObjectResult>();
                _fixture.DbContext.ChangeTracker.Clear();
                var basket = await _fixture.DbContext.Baskets.AsNoTracking().SingleAsync();
                _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
                _fixture.MockHttpContext.HttpContext.Request.Scheme = "https";
                _fixture.MockHttpContext.HttpContext.Request.Host = new HostString("store.example.test");
                await _checkoutSessionService.SaveQuoteTotalShownAsync(basket.Id, draft.Total); // The page with the wallet button

                var charged = -1m;
                CreateStripeExpressParityProviderMock(quoteCurrency, "pi_quote", amount => charged = amount, () => charged);
                var expressService = CreateExpressService(
                    storefrontContext: CreateMultiCurrencyStorefrontContextMock(
                        storeCurrency, quoteCurrency, "¤", quoteCurrency == storeCurrency ? 1m : eurToUsdRate, "GB", isShippingTaxable: false, shippingTaxRate: 0m).Object,
                    exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                    taxProviderManager: _fixture.TaxProviderManagerMock.Object,
                    storeCurrencyCode: storeCurrency,
                    storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
                    taxService: _fixture.GetService<ITaxService>(),
                    taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>());

                var intent = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
                {
                    ProviderAlias = "stripe", MethodAlias = "applepay", CountryCode = "GB"
                });
                var processed = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "applepay",
                    PaymentToken = "pi_quote",
                    CustomerData = new ExpressCheckoutCustomerDataDto
                    {
                        Email = address.Email!, FullName = address.Name, ShippingAddress = MapToExpressAddress(address), BillingAddress = MapToExpressAddress(address)
                    }
                });

                intent.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>().Success.ShouldBeTrue();
                charged.ShouldBe(draft.Total);
                var answer = processed.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
                answer.Success.ShouldBeTrue(answer.ErrorMessage);
                _fixture.DbContext.ChangeTracker.Clear();
                (await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == answer.InvoiceId!.Value)).Total.ShouldBe(draft.Total);
            });
    }

    private static Mock<IStorefrontContextService> CreateMultiCurrencyStorefrontContextMock(
        string storeCurrency,
        string presentmentCurrency,
        string presentmentSymbol,
        decimal presentmentToStoreRate,
        string taxCountryCode,
        bool isShippingTaxable,
        decimal shippingTaxRate)
    {
        var mock = new Mock<IStorefrontContextService>();
        mock.Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(
                CurrencyCode: presentmentCurrency,
                CurrencySymbol: presentmentSymbol,
                DecimalPlaces: 2,
                ExchangeRate: 1m / presentmentToStoreRate,
                StoreCurrencyCode: storeCurrency,
                DisplayPricesIncTax: false,
                TaxCountryCode: taxCountryCode,
                TaxRegionCode: null,
                IsShippingTaxable: isShippingTaxable,
                ShippingTaxRate: shippingTaxRate));
        mock.Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext(
                CurrencyCode: presentmentCurrency,
                CurrencySymbol: presentmentSymbol,
                DecimalPlaces: 2,
                ExchangeRate: 1m / presentmentToStoreRate,
                StoreCurrencyCode: storeCurrency));
        return mock;
    }

    private Mock<IPaymentProvider> CreateStripeExpressParityProviderMock(
        string presentmentCurrency,
        string intentId,
        Action<decimal> onIntentAmountCaptured,
        Func<decimal> getCapturedIntentAmount)
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsRefunds = true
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
            .Setup(x => x.GetExpressCheckoutClientConfigAsync("applepay", It.IsAny<decimal>(), presentmentCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExpressCheckoutClientConfig
            {
                ProviderAlias = "stripe",
                MethodAlias = "applepay",
                IsAvailable = true,
                MethodType = "ApplePay"
            });
        providerMock
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentRequest, CancellationToken>((req, _) => onIntentAmountCaptured(req.Amount))
            .ReturnsAsync(PaymentSessionResult.Widget(
                providerAlias: "stripe",
                methodAlias: "applepay",
                adapterUrl: "/adapter.js",
                jsSdkUrl: "https://js.stripe.com/v3/",
                clientToken: $"{intentId}_secret",
                sessionId: intentId));
        providerMock
            .Setup(x => x.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExpressCheckoutRequest req, CancellationToken _) =>
            {
                var intentMinor = _currencyService.ToMinorUnits(getCapturedIntentAmount(), presentmentCurrency);
                var expectedMinor = _currencyService.ToMinorUnits(req.Amount, req.Currency);
                return intentMinor == expectedMinor
                    ? ExpressCheckoutResult.Completed(intentId, req.Amount)
                    : ExpressCheckoutResult.Failed(
                        $"PaymentIntent amount ({intentMinor}) does not match checkout total ({expectedMinor}).",
                        errorCode: "amount_mismatch");
            });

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
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));

        return providerMock;
    }

    private CheckoutExpressPaymentService CreateExpressService(
        IInvoiceService? invoiceService = null,
        IBasketCalculationService? basketCalculationService = null,
        IStorefrontContextService? storefrontContext = null,
        IExchangeRateCache? exchangeRateCache = null,
        ITaxProviderManager? taxProviderManager = null,
        string storeCurrencyCode = "USD",
        IMerchelloStoreSettingsService? storeSettingsService = null,
        ITaxService? taxService = null,
        ITaxOrchestrationService? taxOrchestrationService = null,
        IMemberManager? memberManager = null,
        ICheckoutService? checkoutService = null)
    {
        var guardService = CreateGuardService(memberManager);
        return new CheckoutExpressPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            invoiceService ?? _invoiceService,
            checkoutService ?? _checkoutService,
            _checkoutSessionService,
            basketCalculationService ?? _fixture.GetService<IBasketCalculationService>(),
            _customerService,
            storefrontContext ?? _fixture.GetService<IStorefrontContextService>(),
            _currencyService,
            exchangeRateCache ?? _fixture.GetService<IExchangeRateCache>(),
            memberManager ?? new Mock<IMemberManager>().Object,
            _addressFactory,
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<LineItemFactory>(),
            guardService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = storeCurrencyCode }),
            _httpContextAccessor,
            new Mock<ILogger<CheckoutExpressPaymentService>>().Object,
            storeSettingsService: storeSettingsService,
            lineItemService: _lineItemService,
            taxProviderManager: taxProviderManager,
            giftCardService: null,
            taxService: taxService,
            taxOrchestrationService: taxOrchestrationService);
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

    [Fact]
    public async Task ExpressCheckout_BasketIsPaidWhileItStarts_AnswersWithThatOrder()
    {
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        provider.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "applepay", DisplayName = "Apple Pay", IntegrationType = PaymentIntegrationType.Widget, IsExpressCheckout = true }
        ]);
        _fixture.PaymentProviderManagerMock.Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                provider.Object, new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true }));
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-EXP-PAID", 40m);
        await PersistBasketAndSessionAsync(basket, session);
        var data = _fixture.CreateDataBuilder();
        var paidInvoice = data.CreateInvoiceWithOrders(1, 1, 40m);
        paidInvoice.BasketId = basket.Id;
        data.CreatePayment(paidInvoice);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var attribution = new Mock<IOrderAttributionService>(); // Runs just before the basket is saved
        attribution.Setup(x => x.ApplyToBasket(It.IsAny<Basket>())).Callback(() => _fixture.DbContext.Baskets.ExecuteDelete());
        var checkout = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.GetService<IServiceProvider>(), attribution.Object);

        var result = await CreateExpressService(checkoutService: checkout).ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = "pi_paid_meanwhile",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session.BillingAddress.Email!,
                FullName = session.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session.ShippingAddress),
                BillingAddress = MapToExpressAddress(session.BillingAddress)
            }
        });

        attribution.Verify(x => x.ApplyToBasket(It.IsAny<Basket>()), Times.AtLeastOnce);
        var answer = result.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        answer.Success.ShouldBeTrue(answer.ErrorMessage);
        answer.InvoiceId.ShouldBe(paidInvoice.Id);
        provider.Verify(x => x.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _fixture.DbContext.Baskets.CountAsync()).ShouldBe(0, "the paid basket came back");
    }

    [Fact]
    public async Task ExpressCheckout_WhenSessionInPickupMode_RejectsQuoteAndProcessWithLocalPickupNotSupported()
    {
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-EXP-PICKUP", 45m);
        await PersistBasketAndSessionAsync(basket, session);

        // Switch persisted session into local pickup mode
        await _checkoutSessionService.SaveFulfillmentModeAsync(
            basket.Id,
            "pickup",
            Guid.NewGuid(),
            ct: CancellationToken.None);

        var expressService = CreateExpressService();

        var quoteResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "GB",
            PostalCode = "SW1A 1AA"
        });
        var quoteDto = quoteResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quoteDto.Success.ShouldBeFalse();
        quoteDto.ErrorCode.ShouldBe("LOCAL_PICKUP_NOT_SUPPORTED");

        var processResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = "tok_pickup_rejected",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session.BillingAddress.Email!,
                FullName = session.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session.ShippingAddress),
                BillingAddress = MapToExpressAddress(session.BillingAddress)
            }
        });
        var processDto = processResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        processDto.Success.ShouldBeFalse();
        processDto.ErrorMessage.ShouldNotBeNull();
        processDto.ErrorMessage!.ShouldContain("pickup", Case.Insensitive);
    }

    [Fact]
    public async Task S05_01_ProcessExpressCheckoutAsync_UnauthenticatedNullCustomerDataOrUnboundStripePi_NeverVoidsOrRefunds()
    {
        const string victimRenewalPi = "pi_victim_subscription_renewal_999";
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsRefunds = true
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
            .ReturnsAsync(ExpressCheckoutResult.Failed("Amount mismatch", errorCode: "amount_mismatch"));

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));

        var expressService = CreateExpressService();

        // Vector 1: Completely unauthenticated request with CustomerData = null and arbitrary Stripe pi_*
        var nullCustomerResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = victimRenewalPi,
            CustomerData = null!
        });
        nullCustomerResult.StatusCode.ShouldBe(400);

        // Vector 2: Empty basket with email supplied and arbitrary Stripe pi_*
        var emptyBasketResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = victimRenewalPi,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = "attacker@example.com"
            }
        });
        emptyBasketResult.StatusCode.ShouldBe(400);

        // Vector 3: Valid attacker basket whose session is bound to a DIFFERENT pi_* (or none), submitting victim pi_*
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-S05-01-ORACLE", 40m);
        await PersistBasketAndSessionAsync(basket, session);
        await _checkoutSessionService.SaveActiveExpressOrderAsync(basket.Id, "pi_attacker_own_intent", "stripe");

        var unboundResult = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = victimRenewalPi,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session.BillingAddress.Email!,
                FullName = session.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session.ShippingAddress),
                BillingAddress = MapToExpressAddress(session.BillingAddress)
            }
        });
        unboundResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>().Success.ShouldBeFalse();

        // Assert zero void or refund calls across all three exploit vectors
        providerMock.Verify(x => x.VoidPaymentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        providerMock.Verify(x => x.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S05_01_CreateExpressPaymentIntentAsync_StampsExpressMetadataAndBindsSession()
    {
        PaymentRequest? capturedRequest = null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsRefunds = true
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
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(PaymentSessionResult.Widget(
                providerAlias: "stripe",
                methodAlias: "applepay",
                adapterUrl: "/adapter.js",
                jsSdkUrl: "https://js.stripe.com/v3/",
                sdkConfig: new Dictionary<string, object>(),
                clientToken: "pi_bound_123_secret_abc",
                sessionId: "pi_bound_123"));

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));

        var (basket, session) = await SeedCheckoutBasketAsync("SKU-S05-01-BIND", 40m);
        await PersistBasketAndSessionAsync(basket, session);

        var expressService = CreateExpressService();
        var intentResult = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            CountryCode = "GB",
            AcceptedTerms = true
        });
        intentResult.StatusCode.ShouldBe(200);

        capturedRequest.ShouldNotBeNull();
        capturedRequest.Metadata.ShouldNotBeNull();
        capturedRequest.Metadata["expressCheckout"].ShouldBe("true");
        capturedRequest.Metadata["basketId"].ShouldBe(basket.Id.ToString());

        var savedSession = await _checkoutSessionService.GetSessionAsync(basket.Id);
        savedSession.ActiveExpressOrderId.ShouldBe("pi_bound_123");
        savedSession.ActiveExpressOrderProvider.ShouldBe("stripe");
    }

    [Fact]
    public async Task ExpressCheckout_ExposesAllowedShippingCountries_AndRejectsUnserviceableDestination()
    {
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
        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));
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

        // SeedCheckoutBasketAsync creates a GB-only warehouse
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-EXP-UNSERV", 40m);
        await PersistBasketAndSessionAsync(basket, session);

        var cacheService = new CacheService(
            new AppCaches(
                new ObjectCacheAppCache(),
                NoAppCache.Instance,
                new IsolatedCaches(_ => new ObjectCacheAppCache())),
            Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }));
        var realLocationsService = new LocationsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new DefaultLocalityCatalog(cacheService),
            cacheService);
        using var scope = _fixture.CreateScope();
        var realCheckoutService = ActivatorUtilities.CreateInstance<CheckoutService>(scope.ServiceProvider, realLocationsService);

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(
                CurrencyCode: "USD",
                CurrencySymbol: "$",
                DecimalPlaces: 2,
                ExchangeRate: 1m,
                StoreCurrencyCode: "USD",
                DisplayPricesIncTax: false,
                TaxCountryCode: "GB",
                TaxRegionCode: null));
        storefrontContextMock
            .Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("USD", "$", 2, 1m, "USD"));

        var expressService = CreateExpressService(
            storefrontContext: storefrontContextMock.Object,
            checkoutService: realCheckoutService);

        // 1. Config exposes AllowedShippingCountries = ["GB"]
        var config = await expressService.GetExpressCheckoutConfigAsync();
        config.AllowedShippingCountries.ShouldBe(["GB"]);

        // 2. CreateExpressPaymentIntentAsync MUST reject unserviceable JP address with 400
        var jpIntent = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            CountryCode = "JP",
            AcceptedTerms = true
        });
        jpIntent.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        jpIntent.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>().Success.ShouldBeFalse();

        // 3. ProcessExpressCheckoutAsync MUST reject unserviceable JP wallet address with 400
        var jpProcess = await expressService.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = "pi_unserviceable_1",
            AcceptedTerms = true,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = "buyer@example.com",
                FullName = "Test Buyer",
                ShippingAddress = new ExpressCheckoutAddressDto
                {
                    AddressOne = "1 Shibuya",
                    TownCity = "Tokyo",
                    PostalCode = "150-0001",
                    CountryCode = "JP"
                }
            }
        });
        jpProcess.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        jpProcess.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>().Success.ShouldBeFalse();
    }

    [Fact]
    public async Task XB02_And_S05_06_StripeRenewalAndMultiPartialRefundWebhooks_ReconcileCleanlyWithoutDrops()
    {
        // Legacy renewal payment stored with in_* TransactionId and stripe:subinv:in_* WebhookEventId
        var legacyInvoice = _fixture.CreateDataBuilder().CreateInvoice(total: 100m);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var legacyRecord = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = legacyInvoice.Id,
            ProviderAlias = "stripe",
            MethodAlias = "cards",
            MethodDisplayName = "Stripe",
            Amount = 100m,
            CurrencyCode = legacyInvoice.CurrencyCode,
            TransactionId = "in_legacy_renewal_77",
            WebhookEventId = "stripe:subinv:in_legacy_renewal_77"
        });
        legacyRecord.Success.ShouldBeTrue();

        // Refund webhook referencing pi_* with fallback in_legacy_renewal_77 resolves the legacy renewal payment
        var legacyRefund = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_legacy_partial_1",
            OriginalTransactionId = "pi_renewal_77",
            FallbackOriginalTransactionIds = ["ch_renewal_77", "in_legacy_renewal_77"],
            Amount = 20m,
            CurrencyCode = legacyInvoice.CurrencyCode,
            WebhookEventId = "evt_ref_legacy_1:re_legacy_partial_1",
            IsCumulativeAmount = false
        });
        legacyRefund.Success.ShouldBeTrue();
        legacyRefund.ResultObject.ShouldNotBeNull();
        legacyRefund.ResultObject.Amount.ShouldBe(-20m);

        // Second partial refund (re_legacy_partial_2) + replay of re_legacy_partial_1 leaves exact $50 total refunded
        var secondPartial = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_legacy_partial_2",
            OriginalTransactionId = "pi_renewal_77",
            FallbackOriginalTransactionIds = ["ch_renewal_77", "in_legacy_renewal_77"],
            Amount = 30m,
            CurrencyCode = legacyInvoice.CurrencyCode,
            WebhookEventId = "evt_ref_legacy_2:re_legacy_partial_2",
            IsCumulativeAmount = false
        });
        secondPartial.Success.ShouldBeTrue();

        var replayFirst = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_legacy_partial_1",
            OriginalTransactionId = "pi_renewal_77",
            FallbackOriginalTransactionIds = ["ch_renewal_77", "in_legacy_renewal_77"],
            Amount = 20m,
            CurrencyCode = legacyInvoice.CurrencyCode,
            WebhookEventId = "evt_ref_legacy_2:re_legacy_partial_1",
            IsCumulativeAmount = false
        });
        replayFirst.Success.ShouldBeTrue();

        // Dispute webhook referencing pi_* with fallback in_legacy_renewal_77 also reconciles onto the legacy renewal
        var legacyDispute = await _paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_legacy_renewal_77",
            OriginalTransactionId = "pi_renewal_77",
            FallbackOriginalTransactionIds = ["ch_renewal_77", "in_legacy_renewal_77"],
            IsResolved = false,
            Amount = 50m,
            CurrencyCode = legacyInvoice.CurrencyCode,
            Reason = "fraudulent",
            WebhookEventId = "evt_dp_legacy_77"
        });
        legacyDispute.Success.ShouldBeTrue();
        legacyDispute.ResultObject.ShouldNotBeNull();
        legacyDispute.ResultObject.IsDisputed.ShouldBeTrue();

        var allPayments = (await _paymentService.GetPaymentsForInvoiceAsync(legacyInvoice.Id)).ToList();
        var totalRefunded = allPayments
            .Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
            .Sum(p => Math.Abs(p.Amount));
        totalRefunded.ShouldBe(50m);
    }

    [Fact]
    public async Task QuoteExpressCheckoutAsync_MultiOptionShipping_OrdersSelectedFirst_HonorsPreselectedSession_AndSwitchesCleanly()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.AddServiceRegion(warehouse, "GB");

        // Deliberately register the more expensive Express option FIRST so ordering bug would surface
        var expressOpt = dataBuilder.CreateShippingOption("Express Shipping", warehouse, fixedCost: 12.99m);
        var standardOpt = dataBuilder.CreateShippingOption("Standard Shipping", warehouse, fixedCost: 4.99m);

        var productRoot = dataBuilder.CreateProductRoot("Test Belt", taxGroup);
        var product = dataBuilder.CreateProduct("Test Belt", productRoot, price: 30.00m);
        product.Sku = "SKU-EXP-SHIP-1";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 20);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");

        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("USD", "$", 2, 1m, "USD"));

        var expressService = CreateExpressService(
            storefrontContext: storefrontContextMock.Object,
            storeCurrencyCode: "USD");

        var expressKey = $"so:{expressOpt.Id}";
        var standardKey = $"so:{standardOpt.Id}";

        // 1. Zero data entered on checkout page: auto-selects cheapest (Standard $4.99) AND puts it FIRST (index 0)
        var zeroDataResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            TownCity = "New York",
            ProviderAlias = "stripe"
        });
        var zeroDataDto = zeroDataResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        zeroDataDto.Success.ShouldBeTrue();
        zeroDataDto.IsShippable.ShouldBeTrue();
        zeroDataDto.Shipping.ShouldBe(4.99m);
        zeroDataDto.Total.ShouldBe(34.99m);
        zeroDataDto.SelectedSelectionKey.ShouldBe(standardKey);
        zeroDataDto.ShippingOptions.Count.ShouldBe(2);
        zeroDataDto.ShippingOptions[0].SelectionKey.ShouldBe(standardKey);
        zeroDataDto.ShippingOptions[0].IsSelected.ShouldBeTrue();
        zeroDataDto.ShippingOptions[1].SelectionKey.ShouldBe(expressKey);
        zeroDataDto.ShippingOptions[1].IsSelected.ShouldBeFalse();

        // 2. Shopper switches shipping inside wallet to Express ($12.99): Express moves to index 0 with recalculated total
        var switchedResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            TownCity = "New York",
            SelectedSelectionKey = expressKey,
            ProviderAlias = "paypal"
        });
        var switchedDto = switchedResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        switchedDto.Success.ShouldBeTrue();
        switchedDto.Shipping.ShouldBe(12.99m);
        switchedDto.Total.ShouldBe(42.99m);
        switchedDto.SelectedSelectionKey.ShouldBe(expressKey);
        switchedDto.ShippingOptions[0].SelectionKey.ShouldBe(expressKey);
        switchedDto.ShippingOptions[0].IsSelected.ShouldBeTrue();

        // 3. Shopper ALREADY selected Express ($12.99) on checkout page before clicking Express wallet:
        // wallet opens with no explicit SelectedSelectionKey -> honors pre-selected Express option!
        var groupId = zeroDataDto.ShippingOptions[0].GroupId;
        await _checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = basket.Id,
            Selections = new Dictionary<Guid, string> { [groupId] = expressKey }
        });

        var preselectedResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            TownCity = "New York",
            ProviderAlias = "stripe"
        });
        var preselectedDto = preselectedResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        preselectedDto.Success.ShouldBeTrue();
        preselectedDto.Shipping.ShouldBe(12.99m);
        preselectedDto.Total.ShouldBe(42.99m);
        preselectedDto.SelectedSelectionKey.ShouldBe(expressKey);
        preselectedDto.ShippingOptions[0].SelectionKey.ShouldBe(expressKey);
        preselectedDto.ShippingOptions[0].IsSelected.ShouldBeTrue();

        // 4. Unshippable destination (AQ) fails cleanly without mutating session
        var unshippableResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "AQ",
            TownCity = "McMurdo",
            ProviderAlias = "paypal"
        });
        var unshippableDto = unshippableResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        unshippableDto.Success.ShouldBeFalse();
        unshippableDto.IsShippable.ShouldBeFalse();
        unshippableDto.ErrorCode.ShouldBe("INVALID_SHIPPING_ADDRESS");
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
