using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Providers.ShopPay;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

[Collection("Integration Tests")]
public class AuditBatchB10GatewayRefundAndWebhookTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB10GatewayRefundAndWebhookTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    /// <summary>Shopify's webhook was faster than the answer to the charge, which has the ID that refunds need.</summary>
    [Fact]
    public async Task S06_05_ShopPay_WebhookBeforeTheCheckoutAnswer_IsTheSamePayment()
    {
        var payments = _fixture.GetService<IPaymentService>();
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();

        await RecordAsync("chk_1", isWebhook: true, order: "gid://shopify/Order/1");
        await RecordAsync("rcpt_1", isWebhook: false, order: "gid://shopify/Order/1");
        await RecordAsync("chk_1", isWebhook: true, order: "gid://shopify/Order/1"); // The same news again
        (await PaymentsAsync()).ShouldHaveSingleItem().TransactionId.ShouldBe("rcpt_1");

        // A second charge stays visible
        await RecordAsync("rcpt_2", isWebhook: false, order: "gid://shopify/Order/2");
        (await PaymentsAsync()).Select(p => p.TransactionId).ShouldBe(["rcpt_1", "rcpt_2"], ignoreOrder: true);

        // Without an Admin API token the answer does not name the order. Nothing proves that the two are one charge.
        await RecordAsync("chk_3", isWebhook: true, order: "gid://shopify/Order/3");
        await RecordAsync("rcpt_3", isWebhook: false, order: null);
        (await PaymentsAsync()).Select(p => p.TransactionId).ShouldBe(["rcpt_1", "rcpt_2", "chk_3", "rcpt_3"], ignoreOrder: true);
        await using var context = _fixture.CreateDbContext();
        (await context.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Notes
            .ShouldContain(n => n.Description!.Contains("chk_3 and rcpt_3") && n.Description.Contains("one charge that was reported twice"));

        async Task RecordAsync(string transactionId, bool isWebhook, string? order)
        {
            _fixture.DbContext.ChangeTracker.Clear();
            var result = await payments.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "shoppay",
                TransactionId = transactionId,
                GatewayReference = order,
                WebhookEventId = isWebhook ? $"evt-{Guid.NewGuid()}" : null,
                IdempotencyKey = isWebhook ? null : $"key-{transactionId}",
                Amount = 100m,
                CurrencyCode = invoice.CurrencyCode
            });
            result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        }

        async Task<List<Payment>> PaymentsAsync()
        {
            await using var db = _fixture.CreateDbContext();
            return await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync();
        }
    }

    [Fact]
    public async Task S06_01_ShopPay_SyncPaymentFollowedByOrdersPaidWebhook_ReconcilesSinglePaymentWithoutOverpaying()
    {
        var paymentService = _fixture.GetService<IPaymentService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("shoppay-sync@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        await builder.SaveChangesAsync();

        // 1. Synchronous Shop Pay capture stores paymentRequestReceipt.token in Payment.TransactionId
        var syncRecord = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "shoppay",
            TransactionId = "rcpt_sync_123",
            Amount = 100m,
            CurrencyCode = "USD",
            CaptureStatus = PaymentCaptureStatus.Captured
        });
        syncRecord.Success.ShouldBeTrue();

        // 2. Seconds later, Shopify sends orders/paid with checkout_token & numeric order ID
        const string webhookSecret = "shoppay_wh_secret_test";
        var shopPayProvider = new ShopPayPaymentProvider(
            NullLogger<ShopPayPaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>());
        await shopPayProvider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["shopDomain"] = "demo-shop.myshopify.com",
            ["shopId"] = "12345678",
            ["clientId"] = "shoppay-client-id",
            ["storefrontAccessToken"] = "sf_token_123",
            ["webhookSecret"] = webhookSecret
        }, isTestMode: false));

        var payload = $$"""
            {
              "id": 9001002003,
              "admin_graphql_api_id": "gid://shopify/Order/9001002003",
              "checkout_token": "chk_456",
              "source_identifier": "{{invoice.Id}}",
              "test": false,
              "currency": "USD",
              "total_price": "100.00",
              "total_price_set": {
                "presentment_money": { "amount": "100.00", "currency_code": "USD" },
                "shop_money": { "amount": "100.00", "currency_code": "USD" }
              }
            }
            """;
        var hmac = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(webhookSecret), Encoding.UTF8.GetBytes(payload)));

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(x => x.GetProviderAsync("shoppay", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                shopPayProvider,
                new PaymentProviderSetting { ProviderAlias = "shoppay", IsEnabled = true, IsTestMode = false }));

        var webhookSecurityMock = new Mock<IWebhookSecurityService>();
        webhookSecurityMock
            .Setup(x => x.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = new PaymentWebhookController(
            providerManagerMock.Object,
            paymentService,
            invoiceService,
            webhookSecurityMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        httpContext.Request.Headers["X-Shopify-Topic"] = "orders/paid";
        httpContext.Request.Headers["X-Shopify-Webhook-Id"] = "wh_shoppay_paid_01";
        httpContext.Request.Headers["X-Shopify-Shop-Domain"] = "demo-shop.myshopify.com";
        httpContext.Request.Headers["X-Shopify-Hmac-Sha256"] = hmac;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var actionResult = await controller.HandleWebhook("shoppay", CancellationToken.None);
        actionResult.ShouldBeOfType<OkObjectResult>();

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.Count.ShouldBe(1);
        payments[0].TransactionId.ShouldBe("rcpt_sync_123");

        var status = await paymentService.GetInvoicePaymentStatusAsync(invoice.Id);
        status.ShouldBe(InvoicePaymentStatus.Paid);
    }

    [Theory]
    [InlineData("gid://shopify/Order/9001002003", true)]
    [InlineData("9001002003", true)]
    [InlineData("chk_async_456", false)]
    public async Task S06_01_ShopPay_RefundPaymentAsync_ResolvesOrderByGidNumericIdAndAsyncCheckoutToken(
        string transactionId,
        bool expectDirectOrderLookup)
    {
        var recordedQueries = new List<string>();
        var handler = new DelegateHttpHandler((req, body) =>
        {
            recordedQueries.Add(body ?? string.Empty);

            if (body != null && body.Contains("shopPayPaymentRequestReceipt", StringComparison.Ordinal))
            {
                // Receipt lookup returns null for async orders/paid checkout_token
                return JsonResponse("""{"data":{"shopPayPaymentRequestReceipt":null}}""");
            }

            if (body != null && body.Contains("GetShopPayOrderForRefund", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "data": {
                        "order": {
                          "id": "gid://shopify/Order/9001002003",
                          "currencyCode": "USD",
                          "transactions": [
                            {
                              "id": "gid://shopify/OrderTransaction/7701",
                              "kind": "SALE",
                              "status": "SUCCESS",
                              "gateway": "shopify_payments",
                              "amountSet": {
                                "presentmentMoney": { "amount": "50.00", "currencyCode": "USD" }
                              }
                            }
                          ]
                        }
                      }
                    }
                    """);
            }

            if (body != null && body.Contains("FindShopPayOrderForRefund", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "data": {
                        "orders": {
                          "nodes": [
                            {
                              "id": "gid://shopify/Order/9001002003",
                              "currencyCode": "USD",
                              "transactions": [
                                {
                                  "id": "gid://shopify/OrderTransaction/7701",
                                  "kind": "CAPTURE",
                                  "status": "SUCCESS",
                                  "gateway": "shopify_payments",
                                  "amountSet": {
                                    "presentmentMoney": { "amount": "50.00", "currencyCode": "USD" }
                                  }
                                }
                              ]
                            }
                          ]
                        }
                      }
                    }
                    """);
            }

            return JsonResponse("""
                {
                  "data": {
                    "refundCreate": {
                      "refund": {
                        "id": "gid://shopify/Refund/555100",
                        "totalRefundedSet": {
                          "presentmentMoney": { "amount": "20.00", "currencyCode": "USD" }
                        }
                      },
                      "userErrors": []
                    }
                  }
                }
                """);
        });

        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));

        var provider = new ShopPayPaymentProvider(
            NullLogger<ShopPayPaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>(),
            httpFactoryMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["shopDomain"] = "demo-shop.myshopify.com",
            ["shopId"] = "12345678",
            ["clientId"] = "shoppay-client-id",
            ["storefrontAccessToken"] = "sf_token_123",
            ["adminAccessToken"] = "shpat_admin_123"
        }, isTestMode: false));

        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = transactionId,
            Amount = 20m,
            Reason = "Customer return"
        });

        refund.Success.ShouldBeTrue(refund.ErrorMessage);
        refund.RefundTransactionId.ShouldBe("gid://shopify/Refund/555100");
        refund.AmountRefunded.ShouldBe(20m);
        if (expectDirectOrderLookup)
        {
            recordedQueries.Count.ShouldBe(2);
            recordedQueries[0].ShouldContain("GetShopPayOrderForRefund");
        }
        else
        {
            recordedQueries.Count.ShouldBe(3);
            recordedQueries[0].ShouldContain("shopPayPaymentRequestReceipt");
            recordedQueries[1].ShouldContain("FindShopPayOrderForRefund");
        }
    }

    [Theory]
    [InlineData("CancelAuthorize", 890, WebhookEventType.Unknown)]
    [InlineData("CancelAuthorize", 891, WebhookEventType.Unknown)]
    [InlineData("CancelAuthorize", 490, WebhookEventType.Unknown)]
    [InlineData("CancelAuthorize", 190, WebhookEventType.PaymentCancelled)]
    [InlineData("Refund", 490, WebhookEventType.RefundFailed)]
    [InlineData("Refund", 890, WebhookEventType.RefundFailed)]
    [InlineData("Refund", 190, WebhookEventType.RefundCompleted)]
    [InlineData("Refund", 791, WebhookEventType.Unknown)]
    [InlineData("Refund", 999, WebhookEventType.RefundUnclear)]
    public async Task S06_04_Buckaroo_SecondaryOperationNon190Pushes_MapToUnknownWithoutVoidingOrFailing(
        string action,
        int statusCode,
        WebhookEventType expectedEventType)
    {
        var currencyService = _fixture.GetService<ICurrencyService>();
        var provider = new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, currencyService);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "site_1",
            ["secretKey"] = "secret_1",
            ["isTestMode"] = "true"
        }));

        var isRefund = string.Equals(action, "Refund", StringComparison.OrdinalIgnoreCase);
        var payload = $$"""
            {
              "Transaction": {
                "Key": "TX_SECONDARY_1",
                "OriginalTransactionKey": "TX_AUTH_ORIG_1",
                "Invoice": "{{Guid.NewGuid()}}",
                "Currency": "EUR",
                "AmountDebit": {{(isRefund ? "0.00" : "25.00")}},
                "AmountCredit": {{(isRefund ? "25.00" : "0.00")}},
                "IsTest": true,
                "Status": { "Code": { "Code": {{statusCode}} } },
                "Services": [ { "Name": "visa", "Action": "{{action}}" } ]
              }
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        if (expectedEventType == WebhookEventType.PaymentCancelled)
        {
            result.OriginalTransactionId.ShouldBe("TX_AUTH_ORIG_1");
        }
    }

    [Fact]
    public async Task S06_05_Buckaroo_IsTestTrueInLiveMode_RejectedInWebhookAndProcessPayment()
    {
        var currencyService = _fixture.GetService<ICurrencyService>();
        var invoiceId = Guid.NewGuid();
        var handler = new DelegateHttpHandler((_, _) => JsonResponse($$"""
            {
              "Key": "TX_LIVE_TEST_1",
              "Invoice": "{{invoiceId:N}}",
              "Currency": "EUR",
              "AmountDebit": 49.99,
              "IsTest": true,
              "Status": { "Code": { "Code": 190 } }
            }
            """));
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));

        var provider = new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, currencyService, httpFactoryMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "live_site",
            ["secretKey"] = "live_secret"
        }, isTestMode: false));

        var webhookPayload = $$"""
            {
              "Transaction": {
                "Key": "TX_LIVE_TEST_1",
                "Invoice": "{{invoiceId}}",
                "Currency": "EUR",
                "AmountDebit": 49.99,
                "IsTest": true,
                "Status": { "Code": { "Code": 190 } }
              }
            }
            """;

        var webhookResult = await provider.ProcessWebhookAsync(webhookPayload, new Dictionary<string, string>());
        webhookResult.Success.ShouldBeFalse();
        webhookResult.ErrorMessage!.ShouldContain("Test-mode");

        var paymentResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "buckaroo",
            CurrencyCode = "EUR",
            Amount = 49.99m,
            RedirectParams = new Dictionary<string, string> { ["brq_transactions"] = "TX_LIVE_TEST_1" }
        });
        paymentResult.Success.ShouldBeFalse();
        paymentResult.ErrorMessage!.ShouldContain("Test-mode");
    }

    [Fact]
    public async Task S05_05_PendingAsyncCapture_RemainsAuthorizedUntilWebhookAndReversesOnDenial()
    {
        // 1. Verify Mollie returns IsPending = true when status == "pending"
        var mollieHandler = new DelegateHttpHandler((_, _) => JsonResponse("""
            {
              "id": "cpt_mollie_pending_1",
              "status": "pending",
              "amount": { "currency": "EUR", "value": "50.00" }
            }
            """));
        var mollieFactory = new Mock<IHttpClientFactory>();
        mollieFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(mollieHandler, disposeHandler: false));
        var mollie = new MolliePaymentProvider(
            NullLogger<MolliePaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>(),
            mollieFactory.Object);
        await mollie.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = "test_mollie_key_12345678901234567890123456"
        }));
        var molliePending = await mollie.CapturePaymentAsync("tr_auth_1", 50m, "EUR");
        molliePending.Success.ShouldBeTrue();
        molliePending.IsPending.ShouldBeTrue();

        // 2. Integration test via PaymentService: pending capture keeps payment Authorized (NOT Paid),
        //    then denial webhook reverses to Voided so invoice stays unpaid.
        var paymentService = _fixture.GetService<IPaymentService>();
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("pending-cap@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        await builder.SaveChangesAsync();

        var authRecord = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "paypal",
            TransactionId = "AUTH_PP_001",
            Amount = 100m,
            CurrencyCode = "USD",
            CaptureStatus = PaymentCaptureStatus.Authorized
        });
        authRecord.Success.ShouldBeTrue();
        var authPayment = authRecord.ResultObject!;

        var stubProviderMock = new Mock<IPaymentProvider>();
        stubProviderMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "paypal",
            DisplayName = "PayPal",
            SupportsAuthAndCapture = true
        });
        stubProviderMock
            .Setup(p => p.CapturePaymentAsync("AUTH_PP_001", It.IsAny<decimal?>(), "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentCaptureResult.Pending("CAP_PP_PENDING_001", 100m, replacePaymentTransactionId: true));

        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("paypal", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                stubProviderMock.Object,
                new PaymentProviderSetting { ProviderAlias = "paypal", IsEnabled = true }));

        var captureResult = await paymentService.CapturePaymentAsync(new CapturePaymentParameters
        {
            PaymentId = authPayment.Id,
            Amount = 100m
        });

        captureResult.Success.ShouldBeTrue();
        captureResult.ResultObject!.CaptureStatus.ShouldBe(PaymentCaptureStatus.Authorized);
        (await paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldNotBe(InvoicePaymentStatus.Paid);

        // Denial webhook arrives referencing the pending capture ID
        var denialResult = await paymentService.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            ProviderAlias = "paypal",
            TransactionId = "CAP_PP_PENDING_001",
            OriginalTransactionId = "AUTH_PP_001",
            InvoiceId = invoice.Id,
            IsCancelled = false,
            Reason = "ECHECK_DECLINED",
            WebhookEventId = "wh_pp_denied_1"
        });
        denialResult.Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        var reloadedPayment = await db.Payments.SingleAsync(p => p.Id == authPayment.Id);
        reloadedPayment.CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        reloadedPayment.PaymentSuccess.ShouldBeFalse();
        (await paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Unpaid);
    }

    [Fact]
    public async Task S06_06_NetsEasy_SplitRefundWebhooks_DeduplicateAgainstCommaDelimitedTransactionId()
    {
        var paymentService = _fixture.GetService<IPaymentService>();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("netseasy-split@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 1000m, customer: customer);
        invoice.CurrencyCode = "DKK";
        invoice.StoreCurrencyCode = "DKK";
        var originalPayment = builder.CreatePayment(invoice, amount: 1000m, paymentMethod: "netseasy");
        originalPayment.TransactionId = "nets_pay_1000";
        originalPayment.PaymentProviderAlias = "netseasy";
        originalPayment.CurrencyCode = "DKK";
        originalPayment.CaptureStatus = PaymentCaptureStatus.Captured;
        originalPayment.PaymentSuccess = true;

        var splitRefund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ParentPaymentId = originalPayment.Id,
            Amount = -500m,
            CurrencyCode = "DKK",
            PaymentType = PaymentType.PartialRefund,
            PaymentMethod = "netseasy",
            PaymentProviderAlias = "netseasy",
            TransactionId = "ref_1,ref_2",
            RefundReason = "Split partial refund",
            PaymentSuccess = true,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.Payments.Add(splitRefund);
        await builder.SaveChangesAsync();

        var wh1 = await paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "netseasy",
            OriginalTransactionId = "nets_pay_1000",
            RefundTransactionId = "ref_1",
            InvoiceId = invoice.Id,
            Amount = 400m,
            CurrencyCode = "DKK",
            WebhookEventId = "nets_evt_ref_1"
        });
        var wh2 = await paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "netseasy",
            OriginalTransactionId = "nets_pay_1000",
            RefundTransactionId = "ref_2",
            InvoiceId = invoice.Id,
            Amount = 100m,
            CurrencyCode = "DKK",
            WebhookEventId = "nets_evt_ref_2"
        });

        wh1.Success.ShouldBeTrue();
        wh2.Success.ShouldBeTrue();

        var allPayments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        var refundRows = allPayments.Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund).ToList();
        refundRows.Count.ShouldBe(1);
        refundRows.Sum(r => Math.Abs(r.Amount)).ShouldBe(500m);
    }

    [Theory]
    [InlineData("stripe", "paybybank", true)]
    [InlineData("stripe", "paypal", false)]
    [InlineData("manual", "manual", false)]
    public async Task UpdateMethodSetting_SwitchingOnAnOptInMethod_ShowsItInCheckoutButNeverUnsupportedMethods(
        string providerAlias,
        string methodAlias,
        bool expectedInCheckout)
    {
        var setting = new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            ProviderKey = providerAlias,
            DisplayName = providerAlias,
            IsEnabled = true,
            IsTestMode = true
        };
        _fixture.DbContext.ProviderConfigurations.Add(setting);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        using var manager = new PaymentProviderManager(
            _fixture.GetService<Merchello.Core.Shared.Reflection.ExtensionManager>(),
            _fixture.GetService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<PaymentProviderManager>.Instance);
        async Task<bool> IsInCheckoutAsync() => (await manager.GetCheckoutPaymentMethodsAsync())
            .Concat(await manager.GetExpressCheckoutMethodsAsync())
            .Any(m => m.ProviderAlias == providerAlias && m.MethodAlias == methodAlias);

        (await IsInCheckoutAsync()).ShouldBeFalse();
        await manager.UpdateMethodSettingAsync(setting.Id, methodAlias, new() { IsEnabled = true });
        (await IsInCheckoutAsync()).ShouldBe(expectedInCheckout);
        await manager.UpdateMethodSettingAsync(setting.Id, methodAlias, new() { IsEnabled = false });
        (await IsInCheckoutAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task RecordWebhookRefundFailure_ReopensRefundableAmountOnceAndNotesInvoice()
    {
        var paymentService = _fixture.GetService<IPaymentService>();
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice("refund-failed@example.com", total: 100m);
        invoice.CurrencyCode = "GBP";
        invoice.StoreCurrencyCode = "GBP";
        var original = builder.CreatePayment(invoice, amount: 100m, paymentMethod: "truelayer");
        original.TransactionId = "tl-pay-1";
        original.PaymentProviderAlias = "truelayer";
        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ParentPaymentId = original.Id,
            Amount = -100m,
            CurrencyCode = "GBP",
            PaymentType = PaymentType.Refund,
            PaymentMethod = "truelayer",
            PaymentProviderAlias = "truelayer",
            TransactionId = "tl-ref-1",
            PaymentSuccess = true,
            DateCreated = DateTime.UtcNow
        });
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (await paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Refunded);

        var parameters = new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "truelayer",
            RefundTransactionId = "tl-ref-1",
            OriginalTransactionId = "tl-pay-1",
            Reason = "insufficient_funds"
        };
        (await paymentService.RecordWebhookRefundFailureAsync(parameters)).ResultObject!.PaymentSuccess.ShouldBeFalse();
        (await paymentService.RecordWebhookRefundFailureAsync(parameters)).Success.ShouldBeTrue();

        (await paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Paid);
        _fixture.DbContext.ChangeTracker.Clear();
        var reloaded = await _fixture.DbContext.Invoices.FindAsync(invoice.Id);
        reloaded!.Notes.Count(n => n.Description!.Contains("insufficient_funds")).ShouldBe(1);
    }

    [Theory]
    [InlineData("nets-ref-1,nets-ref-2")]
    [InlineData("an-id-the-gateway-does-not-know")]
    public async Task RecordWebhookRefundFailure_ForPartOfASplitOrUnknownRefund_AddsOneNoteAndKeepsTheRefund(string storedRefundId)
    {
        var paymentService = _fixture.GetService<IPaymentService>();
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice("split-refund@example.com", total: 100m);
        invoice.CurrencyCode = "SEK";
        invoice.StoreCurrencyCode = "SEK";
        var original = builder.CreatePayment(invoice, amount: 100m, paymentMethod: "netseasy");
        original.TransactionId = "nets-pay-1";
        original.PaymentProviderAlias = "netseasy";
        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ParentPaymentId = original.Id,
            Amount = -100m,
            CurrencyCode = "SEK",
            PaymentType = PaymentType.Refund,
            PaymentMethod = "netseasy",
            PaymentProviderAlias = "netseasy",
            TransactionId = storedRefundId,
            PaymentSuccess = true,
            DateCreated = DateTime.UtcNow
        });
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // The webhook names a charge we never stored, so only the invoice it carries can match it
        var parameters = new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "netseasy",
            RefundTransactionId = "nets-ref-2",
            OriginalTransactionId = "nets-charge-2",
            InvoiceId = invoice.Id,
            Reason = "account_closed"
        };
        await paymentService.RecordWebhookRefundFailureAsync(parameters);
        await paymentService.RecordWebhookRefundFailureAsync(parameters);

        (await paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Refunded);
        _fixture.DbContext.ChangeTracker.Clear();
        var reloaded = await _fixture.DbContext.Invoices.FindAsync(invoice.Id);
        reloaded!.Notes.Count(n => n.Description!.Contains("account_closed")).ShouldBe(1);
    }

    [Fact]
    public async Task S05_07_ManualFullRefundAndRefundCap_WithCompletedStoreCreditRma_RefundsRemaining70WithoutDoubleCount()
    {
        var paymentService = _fixture.GetService<IPaymentService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var currencyService = _fixture.GetService<ICurrencyService>();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("rma-cap@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var payment = builder.CreatePayment(invoice, amount: 100m, paymentMethod: "manual");
        payment.TransactionId = "manual_100";
        payment.PaymentProviderAlias = "manual";
        payment.CurrencyCode = "USD";
        payment.AmountInStoreCurrency = 100m;
        payment.CaptureStatus = PaymentCaptureStatus.Captured;
        payment.PaymentSuccess = true;
        await builder.SaveChangesAsync();

        // Seed a completed $30 Store Credit RMA (GiftCardId != null, RefundPaymentId == null)
        await using (var db = _fixture.CreateDbContext())
        {
            db.Returns.Add(new Return
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                CustomerId = customer.Id,
                RmaNumber = "RMA-B10-001",
                Status = ReturnStatus.Completed,
                RefundAmount = 30m,
                GiftCardId = Guid.NewGuid(),
                RefundPaymentId = null,
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var userMock = new Mock<IUser>();
        userMock.Setup(u => u.Key).Returns(Guid.NewGuid());
        userMock.Setup(u => u.Username).Returns("agent");
        userMock.Setup(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        var groupMock = new Mock<IReadOnlyUserGroup>();
        groupMock.Setup(g => g.Key).Returns(Guid.NewGuid());
        groupMock.Setup(g => g.Alias).Returns("admin");
        userMock.Setup(u => u.Groups).Returns([groupMock.Object]);

        var authMonitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        authMonitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions
        {
            EnforcementMode = MerchelloAuthorizationEnforcementMode.Enforce
        });

        // Test 1: Cumulative $100 cap AND non-cumulative $80 cap MUST allow full remaining $70 refund (no double-counting $30 RMA)
        var evalCumulative = new Mock<IMerchelloPermissionEvaluator>();
        evalCumulative
            .Setup(c => c.GetExplicitRefundCap(userMock.Object))
            .Returns(new EffectiveRefundCap
            {
                CanRefund = true,
                IsUnlimited = false,
                MaxRefundAmount = 100m,
                EnforcePerInvoiceCumulative = true,
                CurrencyCode = "USD"
            });

        var refundAuthCumulative = new RefundAuthorizationService(
            scopeProvider,
            evalCumulative.Object,
            currencyService,
            _fixture.GetService<IExchangeRateCache>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            authMonitor.Object,
            NullLogger<RefundAuthorizationService>.Instance);

        var decisionCumulative = await refundAuthCumulative.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = userMock.Object,
            PaymentId = payment.Id,
            RequestedAmount = null
        });
        decisionCumulative.IsAllowed.ShouldBeTrue(decisionCumulative.DenialReason);
        decisionCumulative.RequestedAmountInStoreCurrency.ShouldBe(70m);
        decisionCumulative.ExistingRefundedInStoreCurrency.ShouldBe(30m);

        var evalPerRefund = new Mock<IMerchelloPermissionEvaluator>();
        evalPerRefund
            .Setup(c => c.GetExplicitRefundCap(userMock.Object))
            .Returns(new EffectiveRefundCap
            {
                CanRefund = true,
                IsUnlimited = false,
                MaxRefundAmount = 80m,
                EnforcePerInvoiceCumulative = false,
                CurrencyCode = "USD"
            });

        var refundAuthPerRefund = new RefundAuthorizationService(
            scopeProvider,
            evalPerRefund.Object,
            currencyService,
            _fixture.GetService<IExchangeRateCache>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            authMonitor.Object,
            NullLogger<RefundAuthorizationService>.Instance);

        var decisionPerRefund = await refundAuthPerRefund.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = userMock.Object,
            PaymentId = payment.Id,
            RequestedAmount = null
        });
        decisionPerRefund.IsAllowed.ShouldBeTrue(decisionPerRefund.DenialReason);
        decisionPerRefund.RequestedAmountInStoreCurrency.ShouldBe(70m);

        // Test 2: PaymentsApiController.ProcessRefund with IsManualRefund = true & Amount = null refunds exact $70 remaining
        var currentUserPermMock = new Mock<IMerchelloCurrentUserPermissionService>();
        currentUserPermMock.Setup(x => x.GetCurrentUser()).Returns(userMock.Object);

        var controller = new PaymentsApiController(
            paymentService,
            _fixture.GetService<IInvoiceService>(),
            currencyService,
            _fixture.PaymentProviderManagerMock.Object,
            refundAuthorizationService: refundAuthCumulative,
            currentUserPermissionService: currentUserPermMock.Object);

        var actionResult = await controller.ProcessRefund(
            payment.Id,
            new ProcessRefundDto
            {
                IsManualRefund = true,
                Amount = null,
                Reason = "Full remaining manual refund"
            },
            CancellationToken.None);

        var ok = actionResult.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<PaymentDto>();
        Math.Abs(dto.Amount).ShouldBe(70m);
    }

    [Fact]
    public async Task S05_08_PaymentWebhookController_WhenRecordPaymentFails_DoesNotSaveVaultedPaymentMethod()
    {
        var invoiceId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        providerMock.Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock.Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = "evt_vault_fail_1",
                TransactionId = "pi_vault_fail_1",
                InvoiceId = invoiceId,
                Amount = 50m,
                CurrencyCode = "EUR",
                VaultedMethodDetails = new VaultConfirmResult
                {
                    Success = true,
                    ProviderMethodId = "pm_should_not_save",
                    ProviderCustomerId = "cus_123",
                    MethodType = SavedPaymentMethodType.Card,
                    CardBrand = "visa",
                    Last4 = "4242"
                }
            });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));

        var failedRecord = new CrudResult<Payment>();
        failedRecord.AddErrorMessage("Payment currency (EUR) does not match invoice currency (USD).");
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock.Setup(s => s.GetPaymentByTransactionIdAsync("pi_vault_fail_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null);
        paymentServiceMock.Setup(s => s.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedRecord);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = invoiceId, CustomerId = customerId, CurrencyCode = "USD", Total = 50m });

        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();

        var webhookSecurityMock = new Mock<IWebhookSecurityService>();
        webhookSecurityMock
            .Setup(x => x.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = new PaymentWebhookController(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            invoiceServiceMock.Object,
            webhookSecurityMock.Object,
            NullLogger<PaymentWebhookController>.Instance,
            savedPaymentMethodService: savedMethodServiceMock.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var actionResult = await controller.HandleWebhook("stripe", CancellationToken.None);
        var statusResult = actionResult.ShouldBeOfType<ObjectResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);

        savedMethodServiceMock.Verify(
            s => s.SaveFromCheckoutAsync(It.IsAny<SavePaymentMethodFromCheckoutParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return handler(request, body);
        }
    }
}
