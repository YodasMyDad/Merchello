using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Checkout;

public class CheckoutOpenBankingReturnAndSubscriptionTests
{
    [Fact]
    public async Task GetPaymentMethodsAsync_WithSubscriptionBasket_ExcludesNonSubscriptionPayByBankMethods()
    {
        var stripeProviderMock = new Mock<IPaymentProvider>();
        stripeProviderMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Constants.PaymentProviders.Aliases.Stripe,
            DisplayName = "Stripe"
        });
        var registeredStripe = new RegisteredPaymentProvider(
            stripeProviderMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true });

        var trueLayerProviderMock = new Mock<IPaymentProvider>();
        trueLayerProviderMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Constants.PaymentProviders.Aliases.TrueLayer,
            DisplayName = "TrueLayer"
        });
        var registeredTrueLayer = new RegisteredPaymentProvider(
            trueLayerProviderMock.Object,
            new PaymentProviderSetting { ProviderAlias = "truelayer", IsEnabled = true });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PaymentMethodDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "cards-elements",
                    DisplayName = "Credit/Debit Card",
                    IntegrationType = PaymentIntegrationType.HostedFields,
                    ShowInCheckout = true,
                    SupportsSubscriptions = true
                },
                new PaymentMethodDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "paybybank",
                    DisplayName = "Pay by Bank",
                    IntegrationType = PaymentIntegrationType.Redirect,
                    ShowInCheckout = true,
                    SupportsSubscriptions = false
                },
                new PaymentMethodDto
                {
                    ProviderAlias = "truelayer",
                    MethodAlias = "pay-by-bank",
                    DisplayName = "Pay by Bank",
                    IntegrationType = PaymentIntegrationType.Redirect,
                    ShowInCheckout = true,
                    SupportsSubscriptions = false
                }
            ]);
        providerManagerMock
            .Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registeredStripe, registeredTrueLayer]);

        var basket = new Basket { Id = Guid.NewGuid() };
        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock.Setup(g => g.BasketHasSubscriptionProducts(basket)).Returns(true);
        guardMock.Setup(g => g.ProviderSupportsSubscriptions(registeredStripe)).Returns(true);
        guardMock.Setup(g => g.ProviderSupportsSubscriptions(registeredTrueLayer)).Returns(false);
        guardMock
            .Setup(g => g.ValidateSubscriptionProviderForProductsAsync(registeredStripe, basket, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var sut = CreateOrchestrationService(
            providerManager: providerManagerMock.Object,
            checkoutService: checkoutServiceMock.Object,
            guardService: guardMock.Object);

        var methods = (await sut.GetPaymentMethodsAsync()).ToList();

        methods.Count.ShouldBe(1);
        methods[0].ProviderAlias.ShouldBe("stripe");
        methods[0].MethodAlias.ShouldBe("cards-elements");
    }

    [Fact]
    public async Task HandleReturnAsync_TrueLayerPaymentIdWithoutInvoiceQueryParam_ResolvesFromSessionAndReconciles()
    {
        var basketId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        var tlPaymentId = "tl-pay-return-001";

        var invoice = new Invoice
        {
            Id = invoiceId,
            BasketId = basketId,
            InvoiceNumber = "INV-1001",
            Total = 55.00m,
            CurrencyCode = "GBP",
            StoreCurrencyCode = "GBP"
        };

        var trueLayerMock = new Mock<IPaymentProvider>();
        trueLayerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Constants.PaymentProviders.Aliases.TrueLayer,
            DisplayName = "TrueLayer"
        });
        var registeredTrueLayer = new RegisteredPaymentProvider(
            trueLayerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "truelayer", IsEnabled = true });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("truelayer", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredTrueLayer);

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Basket { Id = basketId });

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock
            .Setup(s => s.GetSessionAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutSession { BasketId = basketId, InvoiceId = invoiceId });

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(i => i.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);
        invoiceServiceMock
            .Setup(i => i.PublishDeferredInvoiceNotificationsAsync(invoiceId, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var recordedPayment = new Payment
        {
            Id = paymentId,
            InvoiceId = invoiceId,
            PaymentProviderAlias = "truelayer",
            TransactionId = tlPaymentId,
            Amount = 55.00m,
            PaymentSuccess = true,
            PaymentResult = PaymentResult.Completed(tlPaymentId, 55.00m)
        };

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.GetPaymentByTransactionIdAsync(tlPaymentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null);
        paymentServiceMock
            .Setup(p => p.GetPaymentsForInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Unpaid, BalanceDue = 55.00m });
        paymentServiceMock
            .Setup(p => p.ProcessPaymentAsync(
                It.Is<ProcessPaymentRequest>(r =>
                    r.InvoiceId == invoiceId &&
                    r.ProviderAlias == "truelayer" &&
                    r.SessionId == tlPaymentId &&
                    r.Amount == 55.00m &&
                    r.CurrencyCode == "GBP"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment> { ResultObject = recordedPayment });
        paymentServiceMock
            .Setup(p => p.GetInvoicePaymentStatusAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock
            .Setup(g => g.ValidateReturnOwnershipAsync(invoice, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        guardMock
            .Setup(g => g.ValidateInvoicePayable(invoice))
            .Returns((string?)null);
        guardMock
            .Setup(g => g.ResolvePostPurchaseRedirectAsync(invoiceId, "truelayer", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync($"/checkout/confirmation/{invoiceId}");

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString($"?payment_id={tlPaymentId}");

        var sut = CreateOrchestrationService(
            providerManager: providerManagerMock.Object,
            paymentService: paymentServiceMock.Object,
            invoiceService: invoiceServiceMock.Object,
            checkoutService: checkoutServiceMock.Object,
            checkoutSessionService: sessionServiceMock.Object,
            guardService: guardMock.Object,
            httpContext: httpContext);

        var result = await sut.HandleReturnAsync(new PaymentReturnQueryDto());

        result.Success.ShouldBeTrue();
        result.InvoiceId.ShouldBe(invoiceId);
        result.PaymentId.ShouldBe(paymentId);
        result.RedirectUrl.ShouldBe($"/checkout/confirmation/{invoiceId}");
        guardMock.Verify(g => g.SetConfirmationToken(invoiceId), Times.Once);
        guardMock.Verify(g => g.ClearBasketCookieAndSession(invoice.BasketId), Times.Once);
    }

    [Fact]
    public async Task HandleReturnAsync_StripePayByBankCheckoutSession_HandlesPendingAndFailedReturns()
    {
        var invoiceId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-2002",
            Total = 42.00m,
            CurrencyCode = "GBP",
            StoreCurrencyCode = "GBP"
        };

        var stripeMock = new Mock<IPaymentProvider>();
        stripeMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Constants.PaymentProviders.Aliases.Stripe,
            DisplayName = "Stripe"
        });
        var registeredStripe = new RegisteredPaymentProvider(
            stripeMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredStripe);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(i => i.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock
            .Setup(g => g.ValidateReturnOwnershipAsync(invoice, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        guardMock.Setup(g => g.ValidateInvoicePayable(invoice)).Returns((string?)null);

        // Case 1: Bank transfer still processing -> returns Success = true without PaymentId so UI keeps polling
        var pendingPaymentServiceMock = new Mock<IPaymentService>();
        pendingPaymentServiceMock
            .Setup(p => p.GetPaymentsForInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        pendingPaymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Unpaid, BalanceDue = 42.00m });
        pendingPaymentServiceMock
            .Setup(p => p.ProcessPaymentAsync(
                It.Is<ProcessPaymentRequest>(r => r.SessionId == "cs_test_pending_1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment>
            {
                ResultObject = new Payment
                {
                    InvoiceId = invoiceId,
                    PaymentResult = PaymentResult.Pending("pi_pending_1", 42.00m)
                }
            });

        var pendingContext = new DefaultHttpContext();
        pendingContext.Request.QueryString = new QueryString($"?invoiceId={invoiceId}&provider=stripe&sessionId=cs_test_pending_1");

        var pendingSut = CreateOrchestrationService(
            providerManager: providerManagerMock.Object,
            paymentService: pendingPaymentServiceMock.Object,
            invoiceService: invoiceServiceMock.Object,
            guardService: guardMock.Object,
            httpContext: pendingContext);

        var pendingResult = await pendingSut.HandleReturnAsync(new PaymentReturnQueryDto
        {
            InvoiceId = invoiceId,
            Provider = "stripe",
            SessionId = "cs_test_pending_1"
        });

        pendingResult.Success.ShouldBeTrue();
        pendingResult.PaymentId.ShouldBeNull();
        pendingResult.InvoiceId.ShouldBe(invoiceId);

        // Case 2: Bank declined -> returns Success = false immediately so shopper can retry without waiting 30s
        var failedResult = new CrudResult<Payment>
        {
            ResultObject = new Payment
            {
                InvoiceId = invoiceId,
                PaymentResult = PaymentResult.Failed("Bank authorization was declined.", "requires_payment_method")
            }
        };
        failedResult.Messages.Add(new ResultMessage
        {
            Message = "Bank authorization was declined.",
            ResultMessageType = ResultMessageType.Error
        });

        var failedPaymentServiceMock = new Mock<IPaymentService>();
        failedPaymentServiceMock
            .Setup(p => p.GetPaymentsForInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        failedPaymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Unpaid, BalanceDue = 42.00m });
        failedPaymentServiceMock
            .Setup(p => p.ProcessPaymentAsync(
                It.Is<ProcessPaymentRequest>(r => r.SessionId == "cs_test_failed_1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedResult);

        var failedContext = new DefaultHttpContext();
        failedContext.Request.QueryString = new QueryString($"?invoiceId={invoiceId}&provider=stripe&sessionId=cs_test_failed_1");

        var failedSut = CreateOrchestrationService(
            providerManager: providerManagerMock.Object,
            paymentService: failedPaymentServiceMock.Object,
            invoiceService: invoiceServiceMock.Object,
            guardService: guardMock.Object,
            httpContext: failedContext);

        var declinedReturn = await failedSut.HandleReturnAsync(new PaymentReturnQueryDto
        {
            InvoiceId = invoiceId,
            Provider = "stripe",
            SessionId = "cs_test_failed_1"
        });

        declinedReturn.Success.ShouldBeFalse();
        declinedReturn.Message.ShouldBe("Bank authorization was declined.");
        declinedReturn.InvoiceId.ShouldBe(invoiceId);
    }

    [Theory]
    [InlineData("transient", true, false)]
    [InlineData("no-verdict", true, false)]
    [InlineData("mismatch", false, false)]
    [InlineData("requires-action", false, false)]
    [InlineData("declined", false, true)]
    public async Task HandleReturnAsync_OnlyAConfirmedDeclineReleasesGiftCardHolds(
        string outcome,
        bool expectedSuccess,
        bool expectedRelease)
    {
        var harness = new ReturnHarness(total: 100m);
        harness.Payments.Add(harness.CreateGiftCardPayment(30m));
        harness.OnProcess = _ => outcome switch
        {
            "transient" => PaymentResult.TransientFailure("Timed out"),
            "no-verdict" => null,
            "mismatch" => PaymentResult.Failed("Wrong invoice", "invoice_mismatch"),
            "requires-action" => new PaymentResult { Success = false, Status = PaymentResultStatus.RequiresAction, ErrorMessage = "Not authorised" },
            _ => PaymentResult.Failed("Declined", "requires_payment_method")
        };

        var result = await harness.ReturnFromStripeAsync("cs_test_1");

        result.Success.ShouldBe(expectedSuccess);
        result.PaymentId.ShouldBeNull();
        harness.IsGiftCardRefunded.ShouldBe(expectedRelease);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task HandleReturnAsync_PaymentElementNetOfGiftCards_RedeemsThemBeforeVerifying(bool isDeclined, bool expectedSuccess)
    {
        var harness = new ReturnHarness(total: 100m);
        harness.ApplySessionGiftCard();
        harness.OnProcess = request =>
            request.Amount != 70m ? PaymentResult.Failed("Amount mismatch", "amount_mismatch")
            : isDeclined ? PaymentResult.Failed("Declined", "requires_payment_method")
            : PaymentResult.Completed("pi_1", 70m);

        var result = await harness.ReturnFromStripeAsync("pi_1");

        result.Success.ShouldBe(expectedSuccess);
        harness.RedeemedAmount.ShouldBe(30m);
        harness.IsGiftCardRefunded.ShouldBe(isDeclined);
    }

    [Fact]
    public async Task HandleReturnAsync_WebhookRecordedBankShareFirst_RedeemsGiftCardsToCoverTheRest()
    {
        var harness = new ReturnHarness(total: 100m);
        harness.ApplySessionGiftCard();
        harness.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = harness.Invoice.Id,
            PaymentProviderAlias = "stripe",
            TransactionId = "pi_1",
            Amount = 70m,
            PaymentSuccess = true
        });

        var result = await harness.ReturnFromStripeAsync("pi_1");

        result.Success.ShouldBeTrue();
        harness.RedeemedAmount.ShouldBe(30m);
        harness.IsGiftCardRefunded.ShouldBeFalse();
    }

    [Theory]
    [InlineData("unknown", true, false)]
    [InlineData("throttled", true, false)]
    [InlineData("declined", false, true)]
    public async Task HandleReturnAsync_AmazonPay_OnlyReleasesGiftCardsOnceTheOutcomeIsKnown(
        string outcome,
        bool expectedSuccess,
        bool isGiftCardReleased)
    {
        var harness = new ReturnHarness(total: 100m);
        harness.Payments.Add(harness.CreateGiftCardPayment(30m));
        harness.OnProcess = _ => outcome switch
        {
            "unknown" => PaymentResult.TransientFailure("Timed out"),
            "declined" => PaymentResult.Failed("Declined"),
            _ => null
        };

        var result = await harness.ReturnFromAmazonAsync();

        result.Success.ShouldBe(expectedSuccess);
        result.PaymentId.ShouldBeNull();
        harness.IsGiftCardRefunded.ShouldBe(isGiftCardReleased);
    }

    [Theory]
    [InlineData("nets-easy", "?paymentid=gateway-1", true)]
    [InlineData("klarna", "?order_id=gateway-1", true)]
    [InlineData("kustom", "?kustom_order_id=gateway-1", true)]
    [InlineData("klarna", "?order_id={{order_id}}", false)]
    [InlineData("kustom", "?kustom_order_id={checkout.order.id}", false)]
    [InlineData("mollie", "?order_id=gateway-1", false)]
    public async Task HandleReturnAsync_HostedPageReturn_AsksTheGatewayAboutItsOwnReference(
        string providerAlias,
        string queryString,
        bool isGatewayAsked)
    {
        var harness = new ReturnHarness(total: 100m);
        string? lookedUp = null;
        harness.OnProcess = request =>
        {
            lookedUp = request.SessionId;
            return PaymentResult.Completed("gateway-1", 100m);
        };

        var result = await harness.ReturnFromHostedPageAsync(providerAlias, queryString);

        lookedUp.ShouldBe(isGatewayAsked ? "gateway-1" : null);
        result.Success.ShouldBeTrue();
        result.PaymentId.HasValue.ShouldBe(isGatewayAsked);
    }

    [Fact]
    public async Task HandleReturnAsync_ZeroTrialHostedSetupSession_ChargesNothingAndVaultsTheCard()
    {
        var harness = new ReturnHarness(total: 0m);
        harness.Guard
            .Setup(g => g.IsEligibleForZeroBalanceSubscriptionVaultCheckout(null, harness.Invoice, true, 0m))
            .Returns(true);
        ProcessPaymentRequest? processed = null;
        harness.OnProcess = request =>
        {
            processed = request;
            return new PaymentResult
            {
                Success = true,
                Status = PaymentResultStatus.Completed,
                TransactionId = "seti_1",
                Amount = 0m,
                VaultedMethodDetails = new VaultConfirmResult { Success = true, ProviderMethodId = "pm_1" }
            };
        };

        var result = await harness.ReturnFromStripeAsync("cs_test_setup_1");

        result.Success.ShouldBeTrue();
        processed!.Amount.ShouldBe(0m);
        processed.SavePaymentMethod.ShouldBeTrue();
        harness.SavedMethods.Verify(s => s.SaveFromCheckoutAsync(
            It.Is<SavePaymentMethodFromCheckoutParameters>(p => p.ProviderMethodId == "pm_1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("&error=tl_hpp_abandoned", false)]
    public async Task HandleReturnAsync_TrueLayerReturnInAnotherBrowser_NeverInvitesASecondPayment(string extraQuery, bool expectedSuccess)
    {
        var providerManager = new Mock<IPaymentProviderManager>();
        providerManager
            .Setup(m => m.GetProviderAsync("truelayer", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(new Mock<IPaymentProvider>().Object, null));
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?payment_id=tl-pay-1{extraQuery}");

        var result = await CreateOrchestrationService(providerManager: providerManager.Object, httpContext: context)
            .HandleReturnAsync(new PaymentReturnQueryDto());

        result.Success.ShouldBe(expectedSuccess);
        result.InvoiceId.ShouldBeNull();
        result.PaymentId.ShouldBeNull();
        if (expectedSuccess)
        {
            result.Message!.ShouldContain("don't need to pay again");
        }
    }

    /// <summary>
    /// Backs the payment service with an in-memory ledger so invoice coverage follows what each scenario records.
    /// </summary>
    private sealed class ReturnHarness
    {
        private readonly Guid _basketId = Guid.NewGuid();
        private readonly GiftCard _giftCard = new() { Id = Guid.NewGuid() };
        private readonly CheckoutSession _session;
        private readonly Mock<IPaymentService> _paymentService = new();
        private readonly Mock<IGiftCardService> _giftCardService = new();

        public ReturnHarness(decimal total)
        {
            _session = new CheckoutSession { BasketId = _basketId };
            Invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                BasketId = _basketId,
                InvoiceNumber = "INV-1",
                Total = total,
                CurrencyCode = "GBP",
                StoreCurrencyCode = "GBP"
            };

            Guard.Setup(g => g.ValidateReturnOwnershipAsync(Invoice, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            Guard.Setup(g => g.ValidateInvoicePayable(Invoice)).Returns((string?)null);
            SavedMethods
                .Setup(s => s.SaveFromCheckoutAsync(It.IsAny<SavePaymentMethodFromCheckoutParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CrudResult<SavedPaymentMethod> { ResultObject = new SavedPaymentMethod { Id = Guid.NewGuid() } });

            _paymentService
                .Setup(p => p.GetPaymentByTransactionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, CancellationToken _) => Payments.FirstOrDefault(p => p.TransactionId == id));
            _paymentService
                .Setup(p => p.GetPaymentsForInvoiceAsync(Invoice.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Payments.ToList());
            _paymentService
                .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
                .Returns(() => new PaymentStatusDetails { Status = Status, BalanceDue = Invoice.Total - Paid });
            _paymentService
                .Setup(p => p.GetInvoicePaymentStatusAsync(Invoice.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Status);
            _paymentService
                .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProcessPaymentRequest request, CancellationToken _) => Process(request));
            _paymentService
                .Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((RecordPaymentParameters p, CancellationToken _) =>
                {
                    var payment = CreateGiftCardPayment(p.Amount);
                    Payments.Add(payment);
                    return new CrudResult<Payment> { ResultObject = payment };
                });
            _paymentService
                .Setup(p => p.VoidAuthorizationAsync(It.IsAny<VoidPaymentParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((VoidPaymentParameters p, CancellationToken _) =>
                {
                    var payment = Payments.Single(x => x.Id == p.PaymentId);
                    payment.PaymentSuccess = false;
                    return new CrudResult<Payment> { ResultObject = payment };
                });

            _giftCardService
                .Setup(g => g.RedeemAsync(It.IsAny<RedeemGiftCardParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    RedeemedAmount += 30m;
                    return new GiftCardRedemptionResult
                    {
                        Success = true,
                        GiftCard = _giftCard,
                        Transaction = new GiftCardTransaction(),
                        AmountRedeemed = 30m
                    };
                });
            _giftCardService
                .Setup(g => g.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()))
                .Callback(() => IsGiftCardRefunded = true)
                .ReturnsAsync(new CrudResult<GiftCard> { ResultObject = _giftCard });
        }

        public Invoice Invoice { get; }
        public List<Payment> Payments { get; } = [];
        public Mock<ICheckoutPaymentGuardService> Guard { get; } = new();
        public Mock<ISavedPaymentMethodService> SavedMethods { get; } = new();
        public Func<ProcessPaymentRequest, PaymentResult?> OnProcess { get; set; } = _ => null;
        public decimal RedeemedAmount { get; private set; }
        public bool IsGiftCardRefunded { get; private set; }

        private decimal Paid => Payments.Where(p => p.PaymentSuccess).Sum(p => p.Amount);
        private InvoicePaymentStatus Status => Paid >= Invoice.Total ? InvoicePaymentStatus.Paid
            : Paid > 0m ? InvoicePaymentStatus.PartiallyPaid
            : InvoicePaymentStatus.Unpaid;

        public void ApplySessionGiftCard() => _session.AppliedGiftCards.Add(new AppliedGiftCardSessionItem
        {
            GiftCardId = _giftCard.Id,
            Code = "GIFT",
            CurrencyCode = "GBP",
            AppliedAmount = 30m
        });

        public Payment CreateGiftCardPayment(decimal amount) => new()
        {
            Id = Guid.NewGuid(),
            InvoiceId = Invoice.Id,
            PaymentProviderAlias = Constants.PaymentProviders.Aliases.GiftCard,
            TransactionId = $"gc:{_giftCard.Id:N}:{Guid.NewGuid():N}",
            Amount = amount,
            PaymentType = PaymentType.Payment,
            CaptureStatus = PaymentCaptureStatus.Captured,
            PaymentSuccess = true
        };

        public Task<PaymentReturnResultDto> ReturnFromStripeAsync(string token) =>
            token.StartsWith("pi_", StringComparison.Ordinal)
                ? ReturnAsync("stripe", sessionId: null, $"?payment_intent={token}")
                : ReturnAsync("stripe", token);

        public Task<PaymentReturnResultDto> ReturnFromHostedPageAsync(string providerAlias, string queryString) =>
            ReturnAsync(providerAlias, sessionId: null, queryString);

        public Task<PaymentReturnResultDto> ReturnFromAmazonAsync() => ReturnAsync("amazonpay", "amazon-session-1");

        private Task<PaymentReturnResultDto> ReturnAsync(string providerAlias, string? sessionId, string? queryString = null)
        {
            var providerManager = new Mock<IPaymentProviderManager>();
            providerManager
                .Setup(m => m.GetProviderAsync(providerAlias, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegisteredPaymentProvider(new Mock<IPaymentProvider>().Object, null));
            var invoiceService = new Mock<IInvoiceService>();
            invoiceService.Setup(i => i.GetInvoiceAsync(Invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(Invoice);
            var sessionService = new Mock<ICheckoutSessionService>();
            sessionService.Setup(s => s.GetSessionAsync(_basketId, It.IsAny<CancellationToken>())).ReturnsAsync(_session);
            var context = new DefaultHttpContext();
            context.Request.QueryString = new QueryString(queryString);

            return CreateOrchestrationService(
                    providerManager: providerManager.Object,
                    paymentService: _paymentService.Object,
                    invoiceService: invoiceService.Object,
                    checkoutSessionService: sessionService.Object,
                    guardService: Guard.Object,
                    httpContext: context,
                    giftCardService: _giftCardService.Object,
                    savedPaymentMethodService: SavedMethods.Object)
                .HandleReturnAsync(new PaymentReturnQueryDto
                {
                    InvoiceId = Invoice.Id,
                    Provider = providerAlias,
                    SessionId = sessionId
                });
        }

        private CrudResult<Payment> Process(ProcessPaymentRequest request)
        {
            var outcome = OnProcess(request);
            var result = new CrudResult<Payment>();
            if (outcome is not { Success: true })
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = outcome?.ErrorMessage ?? "Too many payment attempts.",
                    ResultMessageType = ResultMessageType.Error
                });
            }

            if (outcome is null)
            {
                return result;
            }

            result.ResultObject = new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = Invoice.Id,
                PaymentProviderAlias = request.ProviderAlias,
                TransactionId = outcome.TransactionId,
                Amount = outcome.Amount ?? 0m,
                PaymentSuccess = outcome.Success,
                PaymentResult = outcome
            };
            if (outcome.Success)
            {
                Payments.Add(result.ResultObject);
            }

            return result;
        }
    }

    private static CheckoutPaymentsOrchestrationService CreateOrchestrationService(
        IPaymentProviderManager? providerManager = null,
        IPaymentService? paymentService = null,
        IInvoiceService? invoiceService = null,
        ICheckoutService? checkoutService = null,
        ICheckoutSessionService? checkoutSessionService = null,
        ICheckoutPaymentGuardService? guardService = null,
        HttpContext? httpContext = null,
        IGiftCardService? giftCardService = null,
        ISavedPaymentMethodService? savedPaymentMethodService = null)
    {
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.Setup(a => a.HttpContext).Returns(httpContext ?? new DefaultHttpContext());

        return new CheckoutPaymentsOrchestrationService(
            providerManager ?? new Mock<IPaymentProviderManager>().Object,
            paymentService ?? new Mock<IPaymentService>().Object,
            savedPaymentMethodService ?? new Mock<ISavedPaymentMethodService>().Object,
            invoiceService ?? new Mock<IInvoiceService>().Object,
            checkoutService ?? new Mock<ICheckoutService>().Object,
            checkoutSessionService ?? new Mock<ICheckoutSessionService>().Object,
            new Mock<ICustomerService>().Object,
            new Mock<IStorefrontContextService>().Object,
            new Mock<IMerchelloNotificationPublisher>().Object,
            new Mock<IMemberManager>().Object,
            httpContextAccessor.Object,
            guardService ?? new Mock<ICheckoutPaymentGuardService>().Object,
            new Mock<ICheckoutExpressPaymentService>().Object,
            new Mock<ICheckoutSavedPaymentService>().Object,
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance,
            giftCardService: giftCardService);
    }
}
