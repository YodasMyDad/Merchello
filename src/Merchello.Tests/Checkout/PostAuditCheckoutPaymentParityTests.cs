using System.Reflection;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// SF-4: an invoice must always be paid with the payment method it was priced for.
/// Express-created invoices are stamped with the express provider/method, and unstamped (legacy) basket invoices
/// are compared against the basket priced for the submitted method on every invoice-id payment path.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditCheckoutPaymentParityTests : IClassFixture<ServiceTestFixture>
{
    private const string ExpressProvider = "stripe";
    private const string ExpressMethod = "applepay";
    private const string FeeProvider = "feecard";
    private const string PlainProvider = "plaincard";
    private const string CardsMethod = "cards";

    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly ISavedPaymentMethodService _savedPaymentMethodService;
    private readonly ICustomerService _customerService;
    private readonly IShippingService _shippingService;
    private readonly ICurrencyService _currencyService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PostAuditCheckoutPaymentParityTests(ServiceTestFixture fixture)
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
        _httpContextAccessor = fixture.GetService<IHttpContextAccessor>();
    }

    [Fact]
    public async Task SF4_FailedExpressCheckout_StampsInvoiceWithExpressMethod_AndBlocksFeeBearingProviderOnInvoiceIdPaths()
    {
        RegisterExpressProvider();
        RegisterCardProvider(FeeProvider, feeAmount: 3m);

        var (basket, session) = await SeedCheckoutBasketAsync("SKU-SF4-EXPRESS", 40m);
        await PersistBasketAndSessionAsync(basket, session);

        // Express submission with a junk token fails AFTER the unpaid invoice was created and bound to the session
        var expressResult = await CreateExpressService().ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = ExpressProvider,
            MethodAlias = ExpressMethod,
            PaymentToken = "junk-token",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session.BillingAddress.Email!,
                FullName = session.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session.ShippingAddress),
                BillingAddress = MapToExpressAddress(session.BillingAddress)
            }
        });
        expressResult.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>().Success.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var invoice = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.BasketId == basket.Id);
        (invoice.PaymentFeeInStoreCurrency ?? 0m).ShouldBe(0m);

        // (a) the express-created invoice records the method it was priced for
        ReadStamp(invoice, Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias).ShouldBe(ExpressProvider);
        ReadStamp(invoice, Constants.ExtendedDataKeys.CheckoutPaymentMethodAlias).ShouldBe(ExpressMethod);

        var orchestration = CreateOrchestrationService();

        // POST checkout/{invoiceId}/pay with the surcharged provider must not charge the fee-free total
        var feeProviderSession = await orchestration.CreatePaymentSessionAsync(invoice.Id, new InitiatePaymentDto
        {
            ProviderAlias = FeeProvider,
            MethodAlias = CardsMethod,
            ReturnUrl = "/checkout/return",
            CancelUrl = "/checkout/cancel"
        });
        feeProviderSession.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        // process-payment by invoice id with the surcharged provider is blocked as well
        var feeProviderProcess = await orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoice.Id,
            ProviderAlias = FeeProvider,
            MethodAlias = CardsMethod,
            PaymentMethodToken = "tok_fee"
        });
        feeProviderProcess.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        // process-saved-payment by invoice id with a saved card on the surcharged provider is blocked as well
        var savedResult = await ProcessSavedPaymentByInvoiceIdAsync(invoice.Id, FeeProvider);
        savedResult.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        // The same provider/method the invoice was priced for is still allowed
        var sameMethodSession = await orchestration.CreatePaymentSessionAsync(invoice.Id, new InitiatePaymentDto
        {
            ProviderAlias = ExpressProvider,
            MethodAlias = ExpressMethod,
            ReturnUrl = "/checkout/return",
            CancelUrl = "/checkout/cancel"
        });
        sameMethodSession.StatusCode.ShouldBe(StatusCodes.Status200OK);
        sameMethodSession.Payload.ShouldBeOfType<PaymentSessionResultDto>().Success.ShouldBeTrue();
    }

    [Fact]
    public async Task SF4_UnstampedBasketInvoice_InvoiceIdPaymentPaths_CompareFeeAgainstBasketPricedForSubmittedMethod()
    {
        RegisterCardProvider(FeeProvider, feeAmount: 3m);
        RegisterCardProvider(PlainProvider, feeAmount: null);

        var (basket, session) = await SeedCheckoutBasketAsync("SKU-SF4-LEGACY", 40m);
        await PersistBasketAndSessionAsync(basket, session);

        // Legacy/unstamped invoice: created for this basket while no payment method was selected (fee-free)
        var createResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);
        createResult.Success.ShouldBeTrue(string.Join("; ", createResult.Messages.Select(m => m.Message)));
        var invoice = createResult.ResultObject!;
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias).ShouldBeFalse();
        (invoice.PaymentFeeInStoreCurrency ?? 0m).ShouldBe(0m);
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);

        var orchestration = CreateOrchestrationService();

        var feeProviderSession = await orchestration.CreatePaymentSessionAsync(invoice.Id, new InitiatePaymentDto
        {
            ProviderAlias = FeeProvider,
            MethodAlias = CardsMethod,
            ReturnUrl = "/checkout/return",
            CancelUrl = "/checkout/cancel"
        });
        feeProviderSession.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        var feeProviderProcess = await orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoice.Id,
            ProviderAlias = FeeProvider,
            MethodAlias = CardsMethod,
            PaymentMethodToken = "tok_fee"
        });
        feeProviderProcess.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        var savedResult = await ProcessSavedPaymentByInvoiceIdAsync(invoice.Id, FeeProvider);
        savedResult.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        // A fee-free provider prices the basket exactly like the unstamped invoice and stays allowed
        var plainProviderSession = await orchestration.CreatePaymentSessionAsync(invoice.Id, new InitiatePaymentDto
        {
            ProviderAlias = PlainProvider,
            MethodAlias = CardsMethod,
            ReturnUrl = "/checkout/return",
            CancelUrl = "/checkout/cancel"
        });
        plainProviderSession.StatusCode.ShouldBe(StatusCodes.Status200OK);
        plainProviderSession.Payload.ShouldBeOfType<PaymentSessionResultDto>().Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData("tok_card", true, "unconfirmed", false, 0)]
    [InlineData("pi_confirmed_in_browser", true, "pending", true, 0)] // The return page can keep asking about this one
    [InlineData("tok_card", false, null, false, 20)]
    public async Task ProcessPayment_KeepsGiftCardsUntilTheOutcomeIsKnown(
        string token,
        bool isUnknown,
        string? expectedStatus,
        bool isSuccess,
        int expectedGiftCardBalance)
    {
        RegisterCardProvider(PlainProvider, feeAmount: null)
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(isUnknown ? PaymentResult.TransientFailure("Timed out") : PaymentResult.Failed("Card declined"));
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-UNKNOWN", 40m);
        await PersistBasketAndSessionAsync(basket, session);
        var invoice = (await _invoiceService.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true)).ResultObject!;
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);
        var giftCardId = await ApplyGiftCardAsync(basket.Id);

        var response = await CreateOrchestrationService().ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoice.Id,
            ProviderAlias = PlainProvider,
            MethodAlias = CardsMethod,
            PaymentMethodToken = token
        });

        var result = response.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        result.Success.ShouldBe(isSuccess);
        result.Status.ShouldBe(expectedStatus);
        (result.RedirectUrl?.Contains($"payment_intent={token}") ?? false).ShouldBe(isSuccess);
        (await GetGiftCardBalanceAsync(giftCardId)).ShouldBe(expectedGiftCardBalance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpressCheckout_OutcomeUnknown_OnlyReleasesGiftCardsWhenThePaymentCouldBeCancelled(bool isConfirmedInBrowser)
    {
        const string token = "pi_express_unknown";
        var provider = RegisterExpressProvider();
        provider
            .Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection reset"));
        provider
            .Setup(p => p.VoidPaymentAsync(token, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentVoidResult.Successful(token));
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-UNKNOWN-EXPRESS", 40m);
        await PersistBasketAndSessionAsync(basket, session);
        var giftCardId = await ApplyGiftCardAsync(basket.Id);
        if (isConfirmedInBrowser)
        {
            await _checkoutSessionService.SaveActiveExpressOrderAsync(basket.Id, token, ExpressProvider);
        }

        var response = await CreateExpressService().ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = ExpressProvider,
            MethodAlias = ExpressMethod,
            PaymentToken = token,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session.BillingAddress.Email!,
                FullName = session.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session.ShippingAddress),
                BillingAddress = MapToExpressAddress(session.BillingAddress)
            }
        });

        var result = response.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("PAYMENT_UNCONFIRMED");
        (await GetGiftCardBalanceAsync(giftCardId)).ShouldBe(isConfirmedInBrowser ? 20m : 0m);
        provider.Verify(p => p.VoidPaymentAsync(token, It.IsAny<CancellationToken>()), isConfirmedInBrowser ? Times.Once : Times.Never);
    }

    /// <summary>
    /// Staff cancel the order while its gift cards are redeemed, and the wallet has charged already. The shopper only reads
    /// that nothing was charged when that money went back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpressCheckout_OrderCancelledWhileTheGiftCardPays_SaysWhatHappenedToTheMoney(bool canVoid)
    {
        const string token = "pi_express_cancelled";
        var provider = RegisterExpressProvider();
        provider
            .Setup(p => p.VoidPaymentAsync(token, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentVoidResult { Success = canVoid });
        provider
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RefundResult.Failure("no"));
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-CANCELLED-EXPRESS", 5m);
        await PersistBasketAndSessionAsync(basket, session);
        var giftCardId = await ApplyGiftCardAsync(basket.Id);
        await _checkoutSessionService.SaveActiveExpressOrderAsync(basket.Id, token, ExpressProvider);
        var payments = CancelsOrderAfterPayment.Create(_paymentService, () =>
        {
            using var db = _fixture.CreateDbContext();
            db.Invoices.Single(x => x.BasketId == basket.Id).IsCancelled = true;
            db.SaveChanges();
        });

        var response = await CreateExpressService(payments).ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = ExpressProvider,
            MethodAlias = ExpressMethod,
            PaymentToken = token,
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session.BillingAddress.Email!,
                FullName = session.BillingAddress.Name,
                ShippingAddress = MapToExpressAddress(session.ShippingAddress),
                BillingAddress = MapToExpressAddress(session.BillingAddress)
            }
        });

        var result = response.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain(canVoid ? "You haven't been charged" : "you may have been charged");
        (await GetGiftCardBalanceAsync(giftCardId)).ShouldBe(20m);
    }

    private async Task<Guid> ApplyGiftCardAsync(Guid basketId)
    {
        var card = (await _fixture.GetService<IGiftCardService>().CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 20m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        })).ResultObject!;
        await _checkoutSessionService.SaveAppliedGiftCardsAsync(basketId,
        [
            new AppliedGiftCardSessionItem
            {
                GiftCardId = card.Id,
                Code = card.Code,
                CurrencyCode = card.CurrencyCode,
                AvailableBalance = 20m,
                AppliedAmount = 20m
            }
        ]);
        return card.Id;
    }

    /// <summary>The real payment service, with something that happens right after the payment of a gift card was recorded.</summary>
    public class CancelsOrderAfterPayment : DispatchProxy
    {
        private IPaymentService _payments = null!;
        private Action _cancel = null!;

        internal static IPaymentService Create(IPaymentService payments, Action cancel)
        {
            var proxy = Create<IPaymentService, CancelsOrderAfterPayment>();
            var state = (CancelsOrderAfterPayment)(object)proxy;
            (state._payments, state._cancel) = (payments, cancel);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var answer = targetMethod!.Invoke(_payments, args);
            if (targetMethod.Name == nameof(IPaymentService.RecordPaymentAsync))
            {
                ((Task)answer!).GetAwaiter().GetResult();
                _cancel();
            }

            return answer;
        }
    }

    private async Task<decimal> GetGiftCardBalanceAsync(Guid giftCardId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return (await _fixture.GetService<IGiftCardService>().GetGiftCardAsync(giftCardId))!.CurrentBalance;
    }

    private async Task<CheckoutApiResult> ProcessSavedPaymentByInvoiceIdAsync(Guid invoiceId, string providerAlias)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer($"saved-{Guid.NewGuid():N}@example.com", "Saved", "Buyer");
        customer.MemberKey = memberKey;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var savedMethod = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProviderAlias = providerAlias,
            MethodType = SavedPaymentMethodType.Card,
            ProviderMethodId = "pm_sf4",
            DisplayLabel = "Visa 4242",
            ExpiryMonth = 12,
            ExpiryYear = DateTime.UtcNow.Year + 2
        };

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = customer.Email, UserName = customer.Email });

        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(s => s.GetPaymentMethodAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(savedMethod);

        var savedService = new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            savedMethodServiceMock.Object,
            _invoiceService,
            _checkoutService,
            _customerService,
            memberManagerMock.Object,
            CreateGuardService(memberManagerMock.Object),
            new Mock<ILogger<CheckoutSavedPaymentService>>().Object,
            checkoutSessionService: _checkoutSessionService,
            checkoutDiscountService: _fixture.GetService<ICheckoutDiscountService>());

        var result = await savedService.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            InvoiceId = invoiceId,
            SavedPaymentMethodId = savedMethod.Id,
            AcceptedTerms = true
        });

        savedMethodServiceMock.Verify(
            s => s.ChargeAsync(It.IsAny<Core.Payments.Services.Parameters.ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
        return result;
    }

    private static string? ReadStamp(Invoice invoice, string key) =>
        invoice.ExtendedData.TryGetValue(key, out var raw)
            ? raw.UnwrapJsonElement()?.ToString()
            : null;

    private Mock<IPaymentProvider> RegisterExpressProvider()
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = ExpressProvider,
            DisplayName = "Stripe"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = ExpressMethod,
                DisplayName = "Apple Pay",
                IntegrationType = PaymentIntegrationType.Widget,
                IsExpressCheckout = true
            }
        ]);
        providerMock
            .Setup(x => x.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExpressCheckoutResult.Failed("Invalid payment token.", errorCode: "invalid_token"));
        providerMock
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentSessionResult.Widget(
                providerAlias: ExpressProvider,
                methodAlias: ExpressMethod,
                adapterUrl: "/adapter.js",
                jsSdkUrl: "https://js.stripe.com/v3/",
                clientToken: "pi_sf4_secret",
                sessionId: "pi_sf4"));

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(ExpressProvider, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = ExpressProvider,
                DisplayName = "Stripe",
                IsEnabled = true
            }));
        return providerMock;
    }

    private Mock<IPaymentProvider> RegisterCardProvider(string providerAlias, decimal? feeAmount)
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = providerAlias,
            DisplayName = providerAlias,
            SupportsVaultedPayments = true
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = CardsMethod,
                DisplayName = "Cards",
                MethodType = PaymentMethodTypes.Cards,
                IntegrationType = PaymentIntegrationType.HostedFields
            }
        ]);
        providerMock
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentSessionResult.Redirect("https://pay.example.test/session", "sess_sf4"));

        var setting = new PaymentProviderSetting
        {
            ProviderAlias = providerAlias,
            DisplayName = providerAlias,
            IsEnabled = true,
            IsVaultingEnabled = true
        };
        if (feeAmount.HasValue)
        {
            setting.SetMethodSettings(
            [
                new PaymentMethodSetting
                {
                    MethodAlias = CardsMethod,
                    IsEnabled = true,
                    FeeType = PaymentFeeType.FixedAmount,
                    FeeAmount = feeAmount.Value
                }
            ]);
        }

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(providerAlias, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, setting));
        return providerMock;
    }

    private CheckoutExpressPaymentService CreateExpressService(IPaymentService? payments = null) =>
        new(
            _fixture.PaymentProviderManagerMock.Object,
            payments ?? _paymentService,
            _savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<IBasketCalculationService>(),
            _customerService,
            _fixture.GetService<IStorefrontContextService>(),
            _currencyService,
            _fixture.GetService<IExchangeRateCache>(),
            new Mock<IMemberManager>().Object,
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<LineItemFactory>(),
            CreateGuardService(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            _httpContextAccessor,
            new Mock<ILogger<CheckoutExpressPaymentService>>().Object,
            lineItemService: _fixture.GetService<ILineItemService>(),
            giftCardService: _fixture.GetService<IGiftCardService>());

    private CheckoutPaymentsOrchestrationService CreateOrchestrationService()
    {
        var memberManager = new Mock<IMemberManager>().Object;
        var guardService = CreateGuardService(memberManager);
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
            CreateExpressService(),
            savedService,
            new Mock<ILogger<CheckoutPaymentsOrchestrationService>>().Object,
            checkoutDiscountService: _fixture.GetService<ICheckoutDiscountService>(),
            giftCardService: _fixture.GetService<IGiftCardService>());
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
        dataBuilder.CreateShippingOption($"Standard-{sku}", warehouse, fixedCost: 5m);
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

        var billingAddress = dataBuilder.CreateTestAddress(email: "parity@example.com", countryCode: "GB", firstName: "Parity", lastName: "Tester");
        var shippingAddress = dataBuilder.CreateTestAddress(email: "parity@example.com", countryCode: "GB", firstName: "Parity", lastName: "Tester");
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
