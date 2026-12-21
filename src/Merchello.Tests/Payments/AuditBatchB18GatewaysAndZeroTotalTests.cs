using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Core.Payments.Providers.Quickpay;
using Merchello.Core.Payments.Providers.Revolut;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Payments;

public class AuditBatchB18GatewaysAndZeroTotalTests
{
    private readonly CurrencyService _currencyService = new(Options.Create(new MerchelloSettings()));

    [Fact]
    public async Task S06_01_NetsEasy_MultiCaptureRefund_TargetsSecondChargeAndSplitsFullRefundAcrossCharges()
    {
        var recordedRefundPosts = new List<(string Url, long Amount, string? IdempotencyKey)>();
        var handler = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path.Contains("/payments/nets_pay_multi", StringComparison.Ordinal))
            {
                return JsonResponse(new
                {
                    payment = new
                    {
                        paymentId = "nets_pay_multi",
                        charges = new object[]
                        {
                            new { chargeId = "chg_first_40", amount = 4000L, refunds = Array.Empty<object>() },
                            new { chargeId = "chg_second_60", amount = 6000L, refunds = Array.Empty<object>() }
                        }
                    }
                });
            }

            if (req.Method == HttpMethod.Post && path.Contains("/refunds", StringComparison.Ordinal))
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var amount = doc.RootElement.GetProperty("amount").GetInt64();
                var idempotency = req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null;
                recordedRefundPosts.Add((path, amount, idempotency));
                return JsonResponse(new { refundId = $"ref_{recordedRefundPosts.Count}" });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        using var provider = new NetsEasyPaymentProvider(
            NullLogger<NetsEasyPaymentProvider>.Instance,
            _currencyService,
            factoryMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "test-secret-key",
            ["webhookSecret"] = "NetsWebhookSecret1234"
        }));

        // 1. Refund 60.00 DKK (6000 minor units) -> MUST target chg_second_60 directly instead of chg_first_40!
        var partialResult = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "nets_pay_multi",
            Amount = 60.00m,
            CurrencyCode = "DKK",
            IdempotencyKey = "idem-partial-60"
        });

        partialResult.Success.ShouldBeTrue(partialResult.ErrorMessage);
        recordedRefundPosts.Count.ShouldBe(1);
        recordedRefundPosts[0].Url.ShouldContain("charges/chg_second_60/refunds");
        recordedRefundPosts[0].Amount.ShouldBe(6000L);

        // 2. Full 100.00 DKK (10000 minor units) refund -> MUST split 4000 -> chg_first_40 and 6000 -> chg_second_60 with distinct deterministic idempotency keys
        recordedRefundPosts.Clear();
        var fullResult = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "nets_pay_multi",
            Amount = 100.00m,
            CurrencyCode = "DKK",
            IdempotencyKey = "idem-full-100"
        });

        fullResult.Success.ShouldBeTrue(fullResult.ErrorMessage);
        fullResult.AmountRefunded.ShouldBe(100.00m);
        recordedRefundPosts.Count.ShouldBe(2);
        recordedRefundPosts[0].Url.ShouldContain("charges/chg_first_40/refunds");
        recordedRefundPosts[0].Amount.ShouldBe(4000L);
        recordedRefundPosts[1].Url.ShouldContain("charges/chg_second_60/refunds");
        recordedRefundPosts[1].Amount.ShouldBe(6000L);
        recordedRefundPosts[0].IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
        recordedRefundPosts[1].IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
        recordedRefundPosts[0].IdempotencyKey.ShouldNotBe(recordedRefundPosts[1].IdempotencyKey);
    }

    [Fact]
    public async Task S06_02_QuickpayAndRevolut_ProcessPaymentAsync_FailClosedWhenInvoiceReferenceIsMissing()
    {
        var invoiceId = Guid.NewGuid();

        // Quickpay omitting variables.invoice_id
        var qpHandler = new DelegateHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(new
        {
            id = 123456L,
            order_id = "ORD-123",
            currency = "DKK",
            accepted = true,
            test_mode = true,
            state = "processed",
            variables = new Dictionary<string, string>(),
            operations = new[]
            {
                new { id = 1, type = "capture", amount = 10000L, pending = false, qp_status_code = "20000", aq_status_code = "20000" }
            }
        })));
        using var qpClient = new HttpClient(qpHandler);
        var qpFactory = new Mock<IHttpClientFactory>();
        qpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(qpClient);
        using var qpProvider = new QuickpayPaymentProvider(
            NullLogger<QuickpayPaymentProvider>.Instance,
            _currencyService,
            qpFactory.Object);
        await qpProvider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = "qp_api_key_123",
            ["privateKey"] = "qp_priv_key_123"
        }, isTestMode: true));

        var qpResult = await qpProvider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "quickpay",
            Amount = 100m,
            CurrencyCode = "DKK",
            SessionId = "123456"
        });
        qpResult.Success.ShouldBeFalse();
        qpResult.ErrorCode.ShouldBe("invoice_mismatch");

        // Revolut omitting merchant_order_data.reference
        var revHandler = new DelegateHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(new
        {
            id = "rev_ord_999",
            state = "completed",
            order_amount = new { value = 10000L, currency = "EUR" }
        })));
        using var revClient = new HttpClient(revHandler);
        var revFactory = new Mock<IHttpClientFactory>();
        revFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(revClient);
        var revProvider = new RevolutPaymentProvider(
            NullLogger<RevolutPaymentProvider>.Instance,
            _currencyService,
            revFactory.Object);
        await revProvider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_sandbox_test",
            ["webhookSigningSecret"] = "wsk_test"
        }, isTestMode: true));

        var revResult = await revProvider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "revolut",
            Amount = 100m,
            CurrencyCode = "EUR",
            SessionId = "rev_ord_999"
        });
        revResult.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task S06_02_CheckoutPaymentsOrchestrationService_ProcessPaymentAsync_RejectsRedirectIntegrationType()
    {
        var invoiceId = Guid.NewGuid();
        var basketId = Guid.NewGuid();
        var basket = new Basket { Id = basketId, Currency = "USD", LineItems = [new LineItem { Id = Guid.NewGuid(), Quantity = 1, Amount = 50m }] };
        var invoice = new Invoice { Id = invoiceId, BasketId = basketId, Total = 50m, CurrencyCode = "USD" };

        var redirectMethod = new PaymentMethodDefinition
        {
            Alias = "redirect-pay",
            DisplayName = "Redirect Pay",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true
        };
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "redirect-gateway",
            DisplayName = "Redirect Gateway"
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns([redirectMethod]);

        var registeredProvider = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "redirect-gateway", IsEnabled = true });

        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock.Setup(m => m.GetProviderAsync("redirect-gateway", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock.Setup(s => s.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock.Setup(g => g.ValidateInvoiceCheckoutOwnershipAsync(
                invoice, invoiceId, "ProcessPayment", basket, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, string.Empty));
        guardMock.Setup(g => g.ValidateInvoicePayable(invoice)).Returns((string?)null);
        guardMock.Setup(g => g.ValidateSubscriptionAndConsentRequirementsAsync(
                basket, invoice, It.IsAny<bool?>(), It.IsAny<bool?>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        guardMock.Setup(g => g.ResolveAuthorizedStorefrontMethod(registeredProvider, "redirect-pay"))
            .Returns((redirectMethod, (string?)null));

        var paymentServiceMock = new Mock<IPaymentService>();

        var orchestration = new CheckoutPaymentsOrchestrationService(
            pmMock.Object,
            paymentServiceMock.Object,
            Mock.Of<ISavedPaymentMethodService>(),
            invoiceServiceMock.Object,
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Mock.Of<IMemberManager>(),
            Mock.Of<IHttpContextAccessor>(),
            guardMock.Object,
            Mock.Of<ICheckoutExpressPaymentService>(),
            Mock.Of<ICheckoutSavedPaymentService>(),
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance);

        var result = await orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoiceId,
            ProviderAlias = "redirect-gateway",
            MethodAlias = "redirect-pay",
            PaymentMethodToken = "tok_redirect"
        });

        result.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var dto = result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        dto.Success.ShouldBeFalse();
        dto.ErrorMessage.ShouldNotBeNull();
        dto.ErrorMessage.ShouldContain("Redirect");
        paymentServiceMock.Verify(
            p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S04_08_CompleteZeroTotalCheckoutAsync_PassesTaxableShippingAmountOverrideExcludingTaxInclusiveProvider()
    {
        var basketId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var basket = new Basket
        {
            Id = basketId,
            Currency = "USD",
            Total = 10m, // Non-zero after calculation so it stops cleanly at tamper guard right after CalculateBasketAsync
            LineItems = [new LineItem { Id = Guid.NewGuid(), LineItemType = LineItemType.Product, Quantity = 1, Amount = 0m }]
        };
        var session = new CheckoutSession
        {
            BasketId = basketId,
            BillingAddress = new Address { Name = "Buyer", Email = "buyer@example.com", CountryCode = "GB" },
            ShippingAddress = new Address { Name = "Buyer", Email = "buyer@example.com", CountryCode = "GB" },
            SelectedShippingOptions = new Dictionary<Guid, string> { [groupId] = "dyn:inclusive-carrier:std" }
        };

        CalculateBasketParameters? capturedCalcParams = null;
        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock.Setup(s => s.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        checkoutServiceMock.Setup(s => s.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        checkoutServiceMock.Setup(s => s.GetOrderGroupsAsync(It.IsAny<GetOrderGroupsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderGroupingResult
            {
                Groups =
                [
                    new OrderGroup
                    {
                        GroupId = groupId,
                        AvailableShippingOptions =
                        [
                            new ShippingOptionInfo
                            {
                                ProviderKey = "inclusive-carrier",
                                ServiceCode = "std",
                                Cost = 15m
                            }
                        ]
                    }
                ]
            });
        checkoutServiceMock
            .Setup(s => s.CalculateBasketAsync(It.IsAny<CalculateBasketParameters>(), It.IsAny<CancellationToken>()))
            .Callback<CalculateBasketParameters, CancellationToken>((p, _) => capturedCalcParams = p)
            .Returns(Task.CompletedTask);

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock.Setup(s => s.GetSessionAsync(basketId, It.IsAny<CancellationToken>())).ReturnsAsync(session);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock.Setup(g => g.BasketHasSubscriptionProducts(basket)).Returns(false);
        guardMock.Setup(g => g.ValidateSubscriptionAndConsentRequirementsAsync(
                basket, null, It.IsAny<bool?>(), It.IsAny<bool?>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        guardMock.Setup(g => g.ValidateCheckoutSession(session)).Returns((true, (string?)null));
        guardMock.Setup(g => g.ValidateCheckoutSessionAsync(session, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, (string?)null));
        guardMock.Setup(g => g.BasketRequiresShipping(basket)).Returns(true);

        var basketCalcMock = new Mock<IBasketCalculationService>();
        basketCalcMock
            .Setup(b => b.DoesShippingProviderIncludeTaxAsync("inclusive-carrier", It.IsAny<Dictionary<string, bool>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var orchestration = new CheckoutPaymentsOrchestrationService(
            Mock.Of<IPaymentProviderManager>(),
            Mock.Of<IPaymentService>(),
            Mock.Of<ISavedPaymentMethodService>(),
            Mock.Of<IInvoiceService>(),
            checkoutServiceMock.Object,
            sessionServiceMock.Object,
            Mock.Of<ICustomerService>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Mock.Of<IMemberManager>(),
            Mock.Of<IHttpContextAccessor>(),
            guardMock.Object,
            Mock.Of<ICheckoutExpressPaymentService>(),
            Mock.Of<ICheckoutSavedPaymentService>(),
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance,
            basketCalculationService: basketCalcMock.Object);

        _ = await orchestration.CompleteZeroTotalCheckoutAsync(new CompleteZeroTotalCheckoutDto());

        capturedCalcParams.ShouldNotBeNull();
        capturedCalcParams!.ShippingAmountOverride.ShouldBe(15m);
        capturedCalcParams.TaxableShippingAmountOverride.ShouldBe(0m);
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
