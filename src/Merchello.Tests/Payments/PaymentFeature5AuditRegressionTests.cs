using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Payments;

public class PaymentFeature5AuditRegressionTests
{
    [Fact]
    public async Task CheckoutPaymentsApiController_OpayoThreeDsReturn_ReadsFormAndQueryCResAndEscapesHtmlSafely()
    {
        var controller = new CheckoutPaymentsApiController(
            new Mock<ICheckoutPaymentsOrchestrationService>().Object,
            Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = "https://store.example.com" }
            }));

        // 1. POST form submission with cres containing HTML breakout payload
        var postContext = new DefaultHttpContext();
        postContext.Request.Method = HttpMethods.Post;
        postContext.Request.ContentType = "application/x-www-form-urlencoded";
        postContext.Request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            ["cres"] = "abc</script><img onerror=alert(1)>"
        });
        controller.ControllerContext = new ControllerContext { HttpContext = postContext };

        var postResult = await controller.OpayoThreeDsReturn(CancellationToken.None);
        var postContent = postResult.ShouldBeOfType<ContentResult>();
        postContent.ContentType.ShouldBe("text/html; charset=utf-8");
        postContent.Content.ShouldNotBeNull();
        postContent.Content!.ShouldContain("opayo-3ds-challenge-complete");
        postContent.Content.ShouldContain("https://store.example.com");
        postContent.Content.ShouldNotContain("</script><img");
        postContent.Content.ShouldContain("\\u003c/script\\u003e", Case.Insensitive);

        // 2. GET fallback with cRes query parameter
        var getContext = new DefaultHttpContext();
        getContext.Request.Method = HttpMethods.Get;
        getContext.Request.QueryString = new QueryString("?cRes=eyJ0cmFuc1N0YXR1cyI6IlkifQ%3D%3D");
        controller.ControllerContext = new ControllerContext { HttpContext = getContext };

        var getResult = await controller.OpayoThreeDsReturn(CancellationToken.None);
        var getContent = getResult.ShouldBeOfType<ContentResult>();
        getContent.Content!.ShouldContain("eyJ0cmFuc1N0YXR1cyI6IlkifQ==");
    }

    [Fact]
    public void CaptureWidgetOrderDto_PaymentMethodData_DeserializesNestedJsonObjects()
    {
        const string json = """
            {
              "orderId": "sp_tok_123",
              "invoiceId": "11111111-1111-1111-1111-111111111111",
              "formData": { "locale": "en-GB" },
              "paymentMethodData": {
                "type": "CARD",
                "billingAddress": {
                  "countryCode": "GB",
                  "postalCode": "SW1A 1AA"
                }
              }
            }
            """;

        var dto = JsonSerializer.Deserialize<CaptureWidgetOrderDto>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        dto.ShouldNotBeNull();
        dto!.OrderId.ShouldBe("sp_tok_123");
        dto.FormData!["locale"].ShouldBe("en-GB");
        dto.PaymentMethodData.ShouldNotBeNull();
        dto.PaymentMethodData!.ShouldContainKey("billingAddress");
    }

    [Fact]
    public async Task PatchPayPalExpressOrderAsync_RejectsInvalidFormatAndUnboundOrMismatchedSessionOrderId()
    {
        var basket = CreateSampleBasket(isDigitalOnly: false);
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            ActiveExpressOrderId = "PAYPAL_BOUND_ORDER_123",
            ActiveExpressOrderProvider = "paypal"
        };

        var harness = CreateExpressHarness(basket, session);

        // 1. Malformed order ID rejected with 400
        var invalidFormat = await harness.Service.PatchPayPalExpressOrderAsync(new PatchPayPalExpressOrderDto
        {
            OrderId = "../bad/order",
            CountryCode = "US"
        });
        invalidFormat.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        // 2. Different PayPal order ID (IDOR attempt) rejected with 403 Forbidden
        var idorAttempt = await harness.Service.PatchPayPalExpressOrderAsync(new PatchPayPalExpressOrderDto
        {
            OrderId = "VICTIM_ORDER_999999",
            CountryCode = "US"
        });
        idorAttempt.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 3. Unbound session (no ActiveExpressOrderId) rejected with 403 Forbidden
        session.ActiveExpressOrderId = null;
        var unboundAttempt = await harness.Service.PatchPayPalExpressOrderAsync(new PatchPayPalExpressOrderDto
        {
            OrderId = "PAYPAL_BOUND_ORDER_123",
            CountryCode = "US"
        });
        unboundAttempt.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 4. Session bound to another provider rejected with 403 Forbidden
        session.ActiveExpressOrderId = "PAYPAL_BOUND_ORDER_123";
        session.ActiveExpressOrderProvider = "stripe";
        var wrongProviderAttempt = await harness.Service.PatchPayPalExpressOrderAsync(new PatchPayPalExpressOrderDto
        {
            OrderId = "PAYPAL_BOUND_ORDER_123",
            CountryCode = "US"
        });
        wrongProviderAttempt.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task CreateWidgetOrderAsync_SubscriptionBasket_RejectsAMethodThatCannotRenewEvenIfItsProviderCan()
    {
        var basket = CreateSampleBasket(isDigitalOnly: false);
        var harness = CreateExpressHarness(basket, new CheckoutSession { BasketId = basket.Id });
        var payLater = new PaymentMethodDefinition
        {
            Alias = "paylater",
            DisplayName = "Pay Later",
            IntegrationType = PaymentIntegrationType.Widget,
            SupportsSubscriptions = false
        };
        var registered = new RegisteredPaymentProvider(
            Mock.Of<IPaymentProvider>(),
            new PaymentProviderSetting { ProviderAlias = "paypal", DisplayName = "PayPal", IsEnabled = true });
        harness.ProviderManager
            .Setup(m => m.GetProviderAsync("paypal", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);
        harness.GuardService
            .Setup(g => g.ResolveAuthorizedStorefrontMethod(registered, "paylater", false, false))
            .Returns((payLater, (string?)null));
        harness.GuardService.Setup(g => g.BasketHasSubscriptionProducts(It.IsAny<Basket?>())).Returns(true);
        harness.GuardService.Setup(g => g.ProviderSupportsSubscriptions(registered)).Returns(true);

        var response = await harness.Service.CreateWidgetOrderAsync("paypal", new CreateWidgetOrderDto { MethodAlias = "paylater" });

        var result = response.Payload.ShouldBeOfType<CreateWidgetOrderResultDto>();
        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("does not support recurring subscriptions");
    }

    [Fact]
    public async Task CaptureWidgetOrderAsync_CompensatesGiftCardsOnNonNavigableRequiresAction_AndPreservesOnNavigableAction()
    {
        var basket = CreateSampleBasket(isDigitalOnly: false);
        var invoiceId = Guid.NewGuid();
        var giftCardId = Guid.NewGuid();
        var giftCardTxId = Guid.NewGuid();
        var giftCardPaymentId = Guid.NewGuid();

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            InvoiceId = invoiceId,
            AppliedGiftCards =
            [
                new AppliedGiftCardSessionItem
                {
                    GiftCardId = giftCardId,
                    Code = "GC-SPLIT-1",
                    MaskedCode = "****1",
                    CurrencyCode = "USD",
                    AppliedAmount = 20m,
                    AvailableBalance = 20m
                }
            ]
        };

        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-GC-1",
            CurrencyCode = "USD",
            StoreCurrencyCode = "USD",
            Total = 100m,
            BillingAddress = new Address { Email = "buyer@example.com", Name = "Buyer" }
        };

        async Task<(CheckoutApiResult Result, Mock<IGiftCardService> GiftCardMock)> RunCaseAsync(string? actionUrl)
        {
            var harness = CreateExpressHarness(basket, session, includeGiftCardService: true);
            harness.InvoiceService
                .Setup(i => i.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(invoice);

            var widgetProvider = new Mock<IPaymentProvider>();
            widgetProvider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
            {
                Alias = "shoppay",
                DisplayName = "Shop Pay"
            });
            widgetProvider.Setup(p => p.GetAvailablePaymentMethods()).Returns(
            [
                new PaymentMethodDefinition
                {
                    Alias = "shoppay",
                    DisplayName = "Shop Pay",
                    IntegrationType = PaymentIntegrationType.Widget,
                    ShowInCheckoutByDefault = true
                }
            ]);

            var registered = new RegisteredPaymentProvider(
                widgetProvider.Object,
                new PaymentProviderSetting { ProviderAlias = "shoppay", DisplayName = "Shop Pay", IsEnabled = true });

            harness.ProviderManager
                .Setup(m => m.GetProviderAsync("shoppay", true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(registered);

            harness.GuardService
                .Setup(g => g.ResolveAuthorizedStorefrontMethod(registered, "shoppay", false, false))
                .Returns((widgetProvider.Object.GetAvailablePaymentMethods()[0], (string?)null));
            harness.GuardService
                .Setup(g => g.ValidateInvoicePayable(invoice))
                .Returns((string?)null);
            harness.GuardService
                .Setup(g => g.ValidateSubscriptionAndConsentRequirementsAsync(
                    It.IsAny<Basket?>(), invoice, It.IsAny<bool?>(), It.IsAny<bool?>(), true, It.IsAny<CancellationToken>()))
                .ReturnsAsync((string?)null);
            harness.GuardService
                .Setup(g => g.ValidateInvoiceCheckoutOwnershipAsync(
                    invoice, invoiceId, It.IsAny<string>(), It.IsAny<Basket?>(), It.IsAny<CheckoutSession?>(), It.IsAny<CancellationToken>(), null))
                .ReturnsAsync((true, string.Empty));

            harness.PaymentService
                .Setup(p => p.GetPaymentsForInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            harness.PaymentService
                .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
                .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Unpaid, BalanceDue = 100m });
            harness.PaymentService
                .Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CrudResult<Payment> { ResultObject = new Payment { Id = giftCardPaymentId, InvoiceId = invoiceId, Amount = 20m } });
            harness.PaymentService
                .Setup(p => p.VoidAuthorizationAsync(It.IsAny<VoidPaymentParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CrudResult<Payment> { ResultObject = new Payment { Id = giftCardPaymentId, CaptureStatus = PaymentCaptureStatus.Voided } });

            harness.GiftCardService!
                .Setup(g => g.RedeemAsync(It.IsAny<RedeemGiftCardParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GiftCardRedemptionResult
                {
                    Success = true,
                    AmountRedeemed = 20m,
                    RemainingBalance = 0m,
                    GiftCard = new GiftCard { Id = giftCardId },
                    Transaction = new GiftCardTransaction { Id = giftCardTxId }
                });
            harness.GiftCardService
                .Setup(g => g.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CrudResult<GiftCard> { ResultObject = new GiftCard { Id = giftCardId } });

            var requiresActionResult = new CrudResult<Payment>
            {
                ResultObject = new Payment
                {
                    InvoiceId = invoiceId,
                    PaymentResult = new PaymentResult
                    {
                        Success = false,
                        Status = PaymentResultStatus.RequiresAction,
                        ErrorMessage = "Action required",
                        ActionRequired = new PaymentActionRequired
                        {
                            Type = "shop_pay_action_required",
                            RedirectUrl = actionUrl
                        }
                    }
                }
            };
            requiresActionResult.AddErrorMessage("Action required");

            harness.PaymentService
                .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(requiresActionResult);

            var apiResult = await harness.Service.CaptureWidgetOrderAsync("shoppay", new CaptureWidgetOrderDto
            {
                OrderId = "sp_tok_req_action",
                InvoiceId = invoiceId,
                MethodAlias = "shoppay"
            });

            return (apiResult, harness.GiftCardService);
        }

        // 1. Non-navigable RequiresAction (null ActionUrl) MUST immediately compensate redeemed gift card
        var (nonNavResult, nonNavGcMock) = await RunCaseAsync(actionUrl: null);
        var nonNavDto = nonNavResult.Payload.ShouldBeOfType<CaptureWidgetOrderResultDto>();
        nonNavDto.RequiresAction.ShouldBeTrue();
        nonNavDto.ActionUrl.ShouldBeNull();
        nonNavGcMock.Verify(
            g => g.RefundToGiftCardAsync(It.Is<RefundToGiftCardParameters>(p => p.GiftCardId == giftCardId && p.Amount == 20m), It.IsAny<CancellationToken>()),
            Times.Once);

        // 2. Navigable RequiresAction (redirect URL present) preserves redeemed gift card while customer completes redirect
        var (navResult, navGcMock) = await RunCaseAsync(actionUrl: "https://shop.app/challenge/123");
        var navDto = navResult.Payload.ShouldBeOfType<CaptureWidgetOrderResultDto>();
        navDto.RequiresAction.ShouldBeTrue();
        navDto.ActionUrl.ShouldBe("https://shop.app/challenge/123");
        navGcMock.Verify(
            g => g.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExpressCheckoutConfig_PopulatesCountryCodeIsDigitalOnlyAndRequiresShipping_InBothBuilders()
    {
        var digitalBasket = CreateSampleBasket(isDigitalOnly: true);
        digitalBasket.ShippingAddress = new Address { CountryCode = "DE" };
        var session = new CheckoutSession
        {
            BasketId = digitalBasket.Id,
            ShippingAddress = new Address { CountryCode = "DE" }
        };

        var harness = CreateExpressHarness(digitalBasket, session);
        harness.GuardService.Setup(g => g.BasketRequiresShipping(digitalBasket)).Returns(false);

        var expressMethod = new PaymentMethodDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            DisplayName = "Apple Pay",
            MethodType = "ApplePay"
        };
        harness.ProviderManager
            .Setup(m => m.GetExpressCheckoutMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([expressMethod]);
        harness.ProviderManager
            .Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredPaymentProvider?)null);

        var fromBasket = await harness.Service.BuildExpressConfigFromBasketAsync(digitalBasket);
        fromBasket.CountryCode.ShouldBe("DE");
        fromBasket.IsDigitalOnly.ShouldBeTrue();
        fromBasket.RequiresShipping.ShouldBeFalse();

        var fromEndpoint = await harness.Service.GetExpressCheckoutConfigAsync();
        fromEndpoint.CountryCode.ShouldBe("DE");
        fromEndpoint.IsDigitalOnly.ShouldBeTrue();
        fromEndpoint.RequiresShipping.ShouldBeFalse();
    }

    [Fact]
    public async Task QuoteExpressCheckoutAsync_AlwaysPassesWarehouseOriginAddressToTaxOrchestration_EvenInDestinationMode()
    {
        var basket = CreateSampleBasket(isDigitalOnly: false);
        basket.Currency = "EUR";
        var session = new CheckoutSession { BasketId = basket.Id };

        var warehouseOrigin = new Address
        {
            AddressOne = "100 Warehouse Way",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB"
        };

        TaxOrchestrationRequest? capturedTaxRequest = null;
        var harness = CreateExpressHarness(
            basket,
            session,
            storeCurrencyCode: "GBP",
            presentmentCurrencyCode: "EUR",
            warehouseOriginAddress: warehouseOrigin,
            onTaxOrchestration: req => capturedTaxRequest = req);

        var result = await harness.Service.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "DE",
            PostalCode = "10115",
            TownCity = "Berlin"
        });

        result.StatusCode.ShouldBe(StatusCodes.Status200OK);
        capturedTaxRequest.ShouldNotBeNull();
        capturedTaxRequest!.TaxCalculationSource.ShouldBe(TaxCalculationSource.Destination);
        capturedTaxRequest.OriginAddress.ShouldNotBeNull();
        capturedTaxRequest.OriginAddress!.CountryCode.ShouldBe("GB");
        capturedTaxRequest.OriginAddress.PostalCode.ShouldBe("SW1A 1AA");
    }

    private static Basket CreateSampleBasket(bool isDigitalOnly)
    {
        var currencyMock = new Mock<ICurrencyService>();
        currencyMock.Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amt, string _) => Math.Round(amt, 2, MidpointRounding.AwayFromZero));

        var lineItemFactory = new LineItemFactory(currencyMock.Object);
        var item = LineItemFactory.CreateCustomLineItem(
            Guid.Empty,
            "Sample Item",
            "SKU-1",
            100m,
            50m,
            1,
            isTaxable: true,
            taxRate: 20m,
            extendedData: isDigitalOnly ? new Dictionary<string, object> { ["IsDigital"] = true } : null);
        item.LineItemType = LineItemType.Product;

        return new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            SubTotal = 100m,
            AdjustedSubTotal = 100m,
            Shipping = isDigitalOnly ? 0m : 10m,
            Tax = 20m,
            Total = isDigitalOnly ? 120m : 130m,
            LineItems = [item],
            BillingAddress = new Address { Email = "buyer@example.com", CountryCode = "US" },
            ShippingAddress = new Address { CountryCode = "US" }
        };
    }

    private sealed record ExpressTestHarness(
        CheckoutExpressPaymentService Service,
        Mock<IPaymentProviderManager> ProviderManager,
        Mock<IPaymentService> PaymentService,
        Mock<IInvoiceService> InvoiceService,
        Mock<ICheckoutService> CheckoutService,
        Mock<ICheckoutSessionService> SessionService,
        Mock<ICheckoutPaymentGuardService> GuardService,
        Mock<IGiftCardService>? GiftCardService);

    private static ExpressTestHarness CreateExpressHarness(
        Basket basket,
        CheckoutSession session,
        bool includeGiftCardService = false,
        string storeCurrencyCode = "USD",
        string presentmentCurrencyCode = "USD",
        Address? warehouseOriginAddress = null,
        Action<TaxOrchestrationRequest>? onTaxOrchestration = null)
    {
        var providerManager = new Mock<IPaymentProviderManager>();
        var paymentService = new Mock<IPaymentService>();
        var savedPaymentMethodService = new Mock<ISavedPaymentMethodService>();
        var invoiceService = new Mock<IInvoiceService>();
        var checkoutService = new Mock<ICheckoutService>();
        var sessionService = new Mock<ICheckoutSessionService>();
        var basketCalcService = new Mock<IBasketCalculationService>();
        var customerService = new Mock<ICustomerService>();
        var storefrontContext = new Mock<IStorefrontContextService>();
        var currencyService = new Mock<ICurrencyService>();
        var exchangeRateCache = new Mock<IExchangeRateCache>();
        var memberManager = new Mock<IMemberManager>();
        var guardService = new Mock<ICheckoutPaymentGuardService>();
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        var giftCardService = includeGiftCardService ? new Mock<IGiftCardService>() : null;
        var lineItemService = new Mock<ILineItemService>();
        var taxOrchestrationService = onTaxOrchestration != null ? new Mock<ITaxOrchestrationService>() : null;
        var warehouseService = warehouseOriginAddress != null ? new Mock<IWarehouseService>() : null;

        currencyService.Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amt, string _) => Math.Round(amt, 2, MidpointRounding.AwayFromZero));
        currencyService.Setup(c => c.ConvertToPresentmentCurrency(It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amt, decimal rate, string _) => Math.Round(amt / rate, 2, MidpointRounding.AwayFromZero));
        currencyService.Setup(c => c.ToMinorUnits(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amt, string _) => (long)Math.Round(amt * 100m, MidpointRounding.AwayFromZero));

        checkoutService.Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        checkoutService.Setup(c => c.EnsureBasketCurrencyAsync(It.IsAny<EnsureBasketCurrencyParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        checkoutService.Setup(c => c.GetOrderGroupsAsync(It.IsAny<GetOrderGroupsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Merchello.Core.Checkout.Strategies.Models.OrderGroupingResult { Groups = [] });

        sessionService.Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);

        storefrontContext.Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext(presentmentCurrencyCode, "$", 2, 1m, storeCurrencyCode));
        storefrontContext.Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(presentmentCurrencyCode, "$", 2, 1m, storeCurrencyCode, false, "US", null));

        if (!string.Equals(storeCurrencyCode, presentmentCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            exchangeRateCache.Setup(e => e.GetRateQuoteAsync(presentmentCurrencyCode, storeCurrencyCode, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ExchangeRateQuote(0.85m, DateTime.UtcNow, "test"));
        }

        lineItemService.Setup(l => l.CalculateFromLineItems(It.IsAny<CalculateLineItemsParameters>()))
            .Returns(new CalculateLineItemsResult
            {
                SubTotal = 100m,
                Discount = 0m,
                AdjustedSubTotal = 100m,
                Shipping = 0m,
                Tax = 19m,
                Total = 119m
            });

        if (taxOrchestrationService != null)
        {
            taxOrchestrationService
                .Setup(t => t.CalculateAsync(It.IsAny<TaxOrchestrationRequest>(), It.IsAny<CancellationToken>()))
                .Callback<TaxOrchestrationRequest, CancellationToken>((req, _) => onTaxOrchestration!(req))
                .ReturnsAsync(TaxOrchestrationResult.Centralized());
        }

        if (warehouseService != null)
        {
            warehouseService
                .Setup(w => w.GetWarehouses(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Warehouse { Id = Guid.NewGuid(), Name = "UK Warehouse", Address = warehouseOriginAddress! }]);
        }

        guardService.Setup(g => g.BasketHasSubscriptionProducts(It.IsAny<Basket?>())).Returns(false);
        guardService.Setup(g => g.InvoiceHasSubscriptionProducts(It.IsAny<Invoice?>())).Returns(false);
        guardService.Setup(g => g.IsInvoiceInActiveStore(It.IsAny<Invoice>())).Returns(true);
        guardService.Setup(g => g.ProviderSupportsSubscriptions(It.IsAny<RegisteredPaymentProvider>())).Returns(false);
        guardService.Setup(g => g.BasketRequiresShipping(It.IsAny<Basket>())).Returns(false);

        httpContextAccessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext());

        var service = new CheckoutExpressPaymentService(
            providerManager.Object,
            paymentService.Object,
            savedPaymentMethodService.Object,
            invoiceService.Object,
            checkoutService.Object,
            sessionService.Object,
            basketCalcService.Object,
            customerService.Object,
            storefrontContext.Object,
            currencyService.Object,
            exchangeRateCache.Object,
            memberManager.Object,
            new AddressFactory(),
            new BasketFactory(),
            new LineItemFactory(currencyService.Object),
            guardService.Object,
            Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = storeCurrencyCode,
                TaxCalculationSource = TaxCalculationSource.Destination
            }),
            httpContextAccessor.Object,
            NullLogger<CheckoutExpressPaymentService>.Instance,
            lineItemService: lineItemService.Object,
            giftCardService: giftCardService?.Object,
            taxOrchestrationService: taxOrchestrationService?.Object,
            warehouseService: warehouseService?.Object);

        return new ExpressTestHarness(
            service,
            providerManager,
            paymentService,
            invoiceService,
            checkoutService,
            sessionService,
            guardService,
            giftCardService);
    }
}
