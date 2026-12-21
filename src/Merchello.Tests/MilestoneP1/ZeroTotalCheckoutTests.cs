using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.MilestoneP1;

[Collection("Integration Tests")]
public class ZeroTotalCheckoutTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ZeroTotalCheckoutTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task ZeroPaymentProvider_RejectsPositiveAmount_AndCompletesZeroAmount()
    {
        var provider = new ZeroPaymentProvider();
        provider.Metadata.Alias.ShouldBe(Constants.PaymentProviders.Aliases.Zero);
        provider.GetAvailablePaymentMethods().Single().ShowInCheckoutByDefault.ShouldBeFalse();

        var sessionFail = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 0.01m,
            Currency = "USD",
            ReturnUrl = "https://example.test/return",
            CancelUrl = "https://example.test/cancel"
        });
        sessionFail.Success.ShouldBeFalse();

        var processFail = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = Constants.PaymentProviders.Aliases.Zero,
            Amount = 10.00m
        });
        processFail.Success.ShouldBeFalse();

        var zeroInvoiceId = Guid.NewGuid();
        var sessionOk = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = zeroInvoiceId,
            Amount = 0m,
            Currency = "USD",
            ReturnUrl = "https://example.test/return",
            CancelUrl = "https://example.test/cancel"
        });
        sessionOk.Success.ShouldBeTrue();

        var processOk = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = zeroInvoiceId,
            ProviderAlias = Constants.PaymentProviders.Aliases.Zero,
            Amount = 0m
        });
        processOk.Success.ShouldBeTrue();
        processOk.Amount.ShouldBe(0m);
        processOk.TransactionId.ShouldBe($"zero-{zeroInvoiceId:N}");
    }

    [Fact]
    public async Task CompleteZeroTotalCheckoutAsync_RejectsNonZeroBasketTamper()
    {
        var addressFactory = new AddressFactory();
        var billing = addressFactory.CreateFromFormData(
            "Jane Paid",
            "100 Main St",
            "",
            "Austin",
            "78701",
            "US",
            "TX",
            null,
            null,
            "jane@example.com");

        var basket = _fixture.CreateDataBuilder().CreateBasket(currencyCode: "USD", currencySymbol: "$");
        basket.BillingAddress = billing;
        basket.ShippingAddress = billing;
        basket.Total = 25.00m;
        basket.LineItems.Add(new LineItem
        {
            Id = Guid.NewGuid(),
            Name = "Paid Item",
            Sku = "PAID-1",
            Amount = 25.00m,
            Quantity = 1,
            LineItemType = LineItemType.Product
        });

        var checkoutService = new Mock<ICheckoutService>();
        checkoutService
            .Setup(s => s.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        checkoutService
            .Setup(s => s.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        checkoutService
            .Setup(s => s.CalculateBasketAsync(It.IsAny<CalculateBasketParameters>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var sessionService = new Mock<ICheckoutSessionService>();
        sessionService
            .Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = billing,
                ShippingAddress = billing
            });

        var guardService = CreatePermissiveGuard(requiresShipping: false);
        var orchestration = CreateOrchestrationService(
            checkoutService.Object,
            sessionService.Object,
            guardService.Object);

        var outcome = await orchestration.CompleteZeroTotalCheckoutAsync(
            new CompleteZeroTotalCheckoutDto(),
            CancellationToken.None);

        outcome.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var result = outcome.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("zero", Case.Insensitive);
    }

    [Fact]
    public async Task CompleteZeroTotalCheckoutAsync_SucceedsForHundredPercentDiscountedBasket()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);
        var productType = dataBuilder.CreateProductType("Apparel", "apparel");
        var productRoot = dataBuilder.CreateProductRoot("Free Promo Tee", taxGroup, productType);
        var product = dataBuilder.CreateProduct("Free Promo Tee", productRoot, price: 25.00m);
        product.Sku = "PROMO-TEE-1";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        var shippingOption = dataBuilder.CreateShippingOption("Free Standard", warehouse, fixedCost: 0m);
        shippingOption.SetShippingCosts(
        [
            new ShippingCost
            {
                Id = Guid.NewGuid(),
                ShippingOptionId = shippingOption.Id,
                CountryCode = "*",
                Cost = 0m
            }
        ]);
        await dataBuilder.SaveChangesAsync();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var paymentService = _fixture.GetService<IPaymentService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var addressFactory = new AddressFactory();
        var billingAddress = addressFactory.CreateFromFormData(
            "Alex Free",
            "100 Main St",
            "",
            "Austin",
            "78701",
            "US",
            "TX",
            null,
            null,
            "alex@example.com");
        var shippingAddress = addressFactory.CreateFromFormData(
            "Alex Free",
            "100 Main St",
            "",
            "Austin",
            "78701",
            "US",
            "TX",
            null,
            null,
            "alex@example.com");

        var basket = dataBuilder.CreateBasket(currencyCode: "USD", currencySymbol: "$");
        basket.ShippingAddress = shippingAddress;
        basket.BillingAddress = billingAddress;

        var productLine = dataBuilder.CreateBasketLineItem(product, 1);
        var discountLine = dataBuilder.CreateDiscountLineItem("100% Promo", "FREE100", -25.00m);
        basket.LineItems.Add(productLine);
        basket.LineItems.Add(discountLine);
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US",
            ShippingAmountOverride = 0m
        });
        basket.Total.ShouldBe(0m);

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = addressFactory.CreateFromFormData(
                "Alex Free", "100 Main St", "", "Austin", "78701", "US", "TX", null, null, "alex@example.com"),
            ShippingAddress = addressFactory.CreateFromFormData(
                "Alex Free", "100 Main St", "", "Austin", "78701", "US", "TX", null, null, "alex@example.com"),
            ShippingSameAsBilling = true
        };

        var mockCheckout = new Mock<ICheckoutService>();
        mockCheckout
            .Setup(s => s.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        mockCheckout
            .Setup(s => s.CalculateBasketAsync(It.IsAny<CalculateBasketParameters>(), It.IsAny<CancellationToken>()))
            .Returns<CalculateBasketParameters, CancellationToken>((p, _) =>
            {
                p.Basket.Total = 0m;
                return Task.CompletedTask;
            });
        mockCheckout
            .Setup(s => s.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockCheckout
            .Setup(s => s.EnsureBasketCurrencyAsync(It.IsAny<EnsureBasketCurrencyParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EnsureBasketCurrencyParameters p, CancellationToken _) => p.Basket);

        var mockSession = new Mock<ICheckoutSessionService>();
        mockSession
            .Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);
        mockSession
            .Setup(s => s.SetInvoiceIdAsync(basket.Id, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var mockStorefront = new Mock<IStorefrontContextService>();
        mockStorefront
            .Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("USD", "$", 2, 1m, "USD"));
        mockStorefront
            .Setup(s => s.GetBasketAvailabilityAsync(
                It.IsAny<IReadOnlyList<LineItem>>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasketLocationAvailability(true, []));

        var guardService = CreatePermissiveGuard(requiresShipping: false);
        var orchestration = CreateOrchestrationService(
            mockCheckout.Object,
            mockSession.Object,
            guardService.Object,
            invoiceService,
            paymentService,
            mockStorefront.Object);

        var outcome = await orchestration.CompleteZeroTotalCheckoutAsync(
            new CompleteZeroTotalCheckoutDto { IdempotencyKey = "zero-free-test-1" },
            CancellationToken.None);

        outcome.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var payload = outcome.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        payload.Success.ShouldBeTrue();
        payload.InvoiceId.ShouldNotBe(Guid.Empty);
        payload.RedirectUrl.ShouldNotBeNull().ShouldContain("/checkout/confirmation/");

        var persistedInvoice = await invoiceService.GetInvoiceAsync(payload.InvoiceId);
        persistedInvoice.ShouldNotBeNull();
        persistedInvoice!.Total.ShouldBe(0m);
        persistedInvoice.Payments.ShouldNotBeNull();
        persistedInvoice.Payments!.Count.ShouldBe(1);
        persistedInvoice.Payments!.First().PaymentProviderAlias.ShouldBe(Constants.PaymentProviders.Aliases.Zero);
        persistedInvoice.Payments!.First().Amount.ShouldBe(0m);

        var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = persistedInvoice.Payments!,
            InvoiceTotal = persistedInvoice.Total,
            CurrencyCode = persistedInvoice.CurrencyCode,
            StoreCurrencyCode = persistedInvoice.StoreCurrencyCode
        });
        paymentStatus.Status.ShouldBe(InvoicePaymentStatus.Paid);
    }

    private static Mock<ICheckoutPaymentGuardService> CreatePermissiveGuard(bool requiresShipping)
    {
        var guard = new Mock<ICheckoutPaymentGuardService>();
        guard.Setup(g => g.ValidateCheckoutSession(It.IsAny<CheckoutSession>()))
            .Returns((true, (string?)null));
        guard.Setup(g => g.ValidateCheckoutSessionAsync(It.IsAny<CheckoutSession>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, (string?)null));
        guard.Setup(g => g.BasketRequiresShipping(It.IsAny<Basket>()))
            .Returns(requiresShipping);
        guard.Setup(g => g.IsAuthenticatedCustomerAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return guard;
    }

    private CheckoutPaymentsOrchestrationService CreateOrchestrationService(
        ICheckoutService checkoutService,
        ICheckoutSessionService checkoutSessionService,
        ICheckoutPaymentGuardService guardService,
        IInvoiceService? invoiceService = null,
        IPaymentService? paymentService = null,
        IStorefrontContextService? storefrontContextService = null)
    {
        var httpAccessor = new Mock<IHttpContextAccessor>();
        httpAccessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext());

        return new CheckoutPaymentsOrchestrationService(
            _fixture.GetService<IPaymentProviderManager>(),
            paymentService ?? _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ISavedPaymentMethodService>(),
            invoiceService ?? _fixture.GetService<IInvoiceService>(),
            checkoutService,
            checkoutSessionService,
            _fixture.GetService<ICustomerService>(),
            storefrontContextService ?? new Mock<IStorefrontContextService>().Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            new Mock<IMemberManager>().Object,
            httpAccessor.Object,
            guardService,
            new Mock<ICheckoutExpressPaymentService>().Object,
            new Mock<ICheckoutSavedPaymentService>().Object,
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance,
            new Mock<ICheckoutDtoMapper>().Object);
    }
}
