using System.Net;
using System.Security.Cryptography;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PaypalServerSdk.Standard;
using PaypalServerSdk.Standard.Authentication;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

[Collection("Integration Tests")]
public class AuditBatchB13PaymentCoreWebhooksRefundsLinksTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _paymentService;

    public AuditBatchB13PaymentCoreWebhooksRefundsLinksTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _paymentService = fixture.GetService<IPaymentService>();
    }

    [Fact]
    public async Task S05_06_WebhookSecurityService_DeduplicatesSequentialReplaysAfterMarkAsProcessed()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var rateLimiter = _fixture.GetService<IRateLimiter>();
        var securityService = new WebhookSecurityService(scopeProvider, rateLimiter, NullLogger<WebhookSecurityService>.Instance);

        var eventId = $"evt_dispute_replay_{Guid.NewGuid():N}";

        (await securityService.HasBeenProcessedAsync("stripe", eventId)).ShouldBeFalse();
        (await securityService.TryMarkAsProcessingAsync("stripe", eventId)).ShouldBeTrue();
        securityService.MarkAsProcessed("stripe", eventId);

        // Sequential replay of a non-payment-row event (e.g., DisputeOpened / PaymentFailed) must be detected as already processed
        (await securityService.HasBeenProcessedAsync("stripe", eventId)).ShouldBeTrue();
        (await securityService.TryMarkAsProcessingAsync("stripe", eventId)).ShouldBeFalse();
    }

    [Fact]
    public async Task S05_06_RecordPaymentDisputeAsync_IsIdempotentAndSkipsDuplicateNotification()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.TransactionId = "txn_dispute_idem_1";
        payment.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var notificationMock = new Mock<IMerchelloNotificationPublisher>();
        var paymentService = new PaymentService(
            _fixture.GetService<IPaymentProviderManager>(),
            scopeProvider,
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<ICurrencyService>(),
            notificationMock.Object,
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }),
            NullLogger<PaymentService>.Instance);

        var disputeParams = new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            OriginalTransactionId = "txn_dispute_idem_1",
            DisputeId = "dp_001",
            InvoiceId = invoice.Id,
            IsResolved = false,
            Reason = "fraudulent",
            Amount = 100m
        };

        var first = await paymentService.RecordPaymentDisputeAsync(disputeParams);
        first.Success.ShouldBeTrue();
        var firstDisputedUtc = first.ResultObject!.DateDisputedUtc;
        firstDisputedUtc.ShouldNotBeNull();

        // Replay of the exact same open dispute must not re-fire notification or mutate DateDisputedUtc
        var replay = await paymentService.RecordPaymentDisputeAsync(disputeParams);
        replay.Success.ShouldBeTrue();
        replay.ResultObject!.DateDisputedUtc.ShouldBe(firstDisputedUtc);

        notificationMock.Verify(
            n => n.PublishAsync(It.IsAny<PaymentDisputeOpenedNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task S05_06_Mollie_FetchVerifiesClassicWhenSigningSecretConfigured_AndAcceptsRetriedNextGenEventButRejectsFutureOrForged()
    {
        var httpFactory = CreateMockHttpClientFactory((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/payments/tr_classic123", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"tr_classic123","status":"paid"}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"status":404,"title":"Not Found"}""", Encoding.UTF8, "application/json")
                });
        var provider = new MolliePaymentProvider(
            NullLogger<MolliePaymentProvider>.Instance,
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" })),
            httpFactory);

        const string signingSecret = "whsec_mollie_test_secret";
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = "test_mollie_api_key",
            ["webhookSigningSecret"] = signingSecret
        }, isTestMode: true));

        // Classic per-payment webhooks are unsigned by design and keep arriving when webhookSigningSecret is configured
        // (the provider registers a webhookUrl on every payment): they are verified by fetching the payment from Mollie.
        (await provider.ValidateWebhookAsync("id=tr_classic123", new Dictionary<string, string>())).ShouldBeTrue();
        (await provider.ValidateWebhookAsync("id=tr_unknown999", new Dictionary<string, string>())).ShouldBeFalse();

        // Signed Next-Gen JSON payload with an old createdAt is a retried delivery (Mollie retries for ~26 hours;
        // createdAt is the event creation time) and MUST be accepted; replay is handled by event-id dedupe
        var staleTimestamp = DateTimeOffset.UtcNow.AddMinutes(-30).ToString("O");
        var stalePayload = $$"""{"resource":"event","id":"evt_stale_1","type":"payment.paid","createdAt":"{{staleTimestamp}}"}""";
        var staleSig = ComputeMollieSignature(stalePayload, signingSecret);

        (await provider.ValidateWebhookAsync(stalePayload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = staleSig
        })).ShouldBeTrue();

        // Forged signature on the same payload, and unsigned JSON, MUST still be rejected
        (await provider.ValidateWebhookAsync(stalePayload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = ComputeMollieSignature(stalePayload, "not-the-signing-secret")
        })).ShouldBeFalse();
        (await provider.ValidateWebhookAsync(stalePayload, new Dictionary<string, string>())).ShouldBeFalse();

        // Signed Next-Gen JSON payload with a far-future createdAt MUST be rejected
        var futureTimestamp = DateTimeOffset.UtcNow.AddHours(1).ToString("O");
        var futurePayload = $$"""{"resource":"event","id":"evt_future_1","type":"payment.paid","createdAt":"{{futureTimestamp}}"}""";

        (await provider.ValidateWebhookAsync(futurePayload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = ComputeMollieSignature(futurePayload, signingSecret)
        })).ShouldBeFalse();

        // Signed Next-Gen JSON payload with fresh createdAt MUST succeed
        var freshTimestamp = DateTimeOffset.UtcNow.ToString("O");
        var freshPayload = $$"""{"resource":"event","id":"evt_fresh_1","type":"payment.paid","createdAt":"{{freshTimestamp}}"}""";
        var freshSig = ComputeMollieSignature(freshPayload, signingSecret);

        (await provider.ValidateWebhookAsync(freshPayload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = freshSig
        })).ShouldBeTrue();
    }

    [Fact]
    public async Task S05_06_PayPal_RejectsStaleTransmissionTime_AndWorldPay_AcceptsRetriedOldEventButRejectsFutureOrForged()
    {
        // 1. PayPal: PAYPAL-TRANSMISSION-TIME older than PayPal's 3-day retry period rejected before calling PayPal verify API
        var verifyCalls = 0;
        var paypalHttpFactory = CreateMockHttpClientFactory((_, _) =>
        {
            verifyCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"verification_status":"SUCCESS"}""", Encoding.UTF8, "application/json")
            };
        });
        var paypal = new PayPalPaymentProvider(paypalHttpFactory, null, NullLogger<PayPalPaymentProvider>.Instance);
        await paypal.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "cid",
            ["clientSecret"] = "csec",
            ["webhookId"] = "WH-123"
        }, isTestMode: true));

        var stalePayPalHeaders = new Dictionary<string, string>
        {
            ["PAYPAL-TRANSMISSION-ID"] = "tx-1",
            ["PAYPAL-TRANSMISSION-TIME"] = DateTimeOffset.UtcNow.AddDays(-4).ToString("O"),
            ["PAYPAL-CERT-URL"] = "https://api.sandbox.paypal.com/cert",
            ["PAYPAL-AUTH-ALGO"] = "SHA256withRSA",
            ["PAYPAL-TRANSMISSION-SIG"] = "sig"
        };

        (await paypal.ValidateWebhookAsync("""{"id":"WH-EVT-1"}""", stalePayPalHeaders)).ShouldBeFalse();
        verifyCalls.ShouldBe(0);

        // 2. WorldPay: eventTimestamp is the event's own date and Worldpay retries the identical event for up to a week,
        //    so an old eventTimestamp with a valid HMAC signature is a retried delivery and MUST be accepted
        //    (replay is handled by event-id dedupe); a far-future eventTimestamp or forged signature is rejected
        const string wpSecret = "wp_stale_secret";
        var wpProvider = new WorldPayPaymentProvider(
            NullLogger<WorldPayPaymentProvider>.Instance,
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" })),
            CreateMockHttpClientFactory((_, _) => new HttpResponseMessage(HttpStatusCode.OK)));
        await wpProvider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["serviceKey"] = "u",
            ["clientKey"] = "p",
            ["merchantEntity"] = "entity",
            ["webhookSecret"] = wpSecret
        }, isTestMode: true));

        var staleWpPayload = $$$"""{"eventId":"evt_wp_stale","eventTimestamp":"{{{DateTimeOffset.UtcNow.AddMinutes(-45):O}}}","eventDetails":{"type":"sentForSettlement"}}""";
        var wpSigHash = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(wpSecret), Encoding.UTF8.GetBytes(staleWpPayload))).ToLowerInvariant();

        (await wpProvider.ValidateWebhookAsync(staleWpPayload, new Dictionary<string, string>
        {
            ["Event-Signature"] = $"1/SHA256/{wpSigHash}"
        })).ShouldBeTrue();

        var forgedWpSigHash = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("not-the-webhook-secret"), Encoding.UTF8.GetBytes(staleWpPayload))).ToLowerInvariant();
        (await wpProvider.ValidateWebhookAsync(staleWpPayload, new Dictionary<string, string>
        {
            ["Event-Signature"] = $"1/SHA256/{forgedWpSigHash}"
        })).ShouldBeFalse();

        var futureWpPayload = $$$"""{"eventId":"evt_wp_future","eventTimestamp":"{{{DateTimeOffset.UtcNow.AddHours(1):O}}}","eventDetails":{"type":"sentForSettlement"}}""";
        var futureWpSigHash = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(wpSecret), Encoding.UTF8.GetBytes(futureWpPayload))).ToLowerInvariant();
        (await wpProvider.ValidateWebhookAsync(futureWpPayload, new Dictionary<string, string>
        {
            ["Event-Signature"] = $"1/SHA256/{futureWpSigHash}"
        })).ShouldBeFalse();
    }

    [Fact]
    public async Task S05_07_PaymentWebhookController_Returns500AndClearsProcessingMarker_WhenCaptureTransitionFails()
    {
        var invoiceId = Guid.NewGuid();
        var authPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            TransactionId = "txn_capture_fail_1",
            Amount = 75m,
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Authorized
        };

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        providerMock.Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock.Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebhookProcessingResult.Successful(
                WebhookEventType.PaymentCompleted,
                transactionId: "txn_capture_fail_1",
                invoiceId: invoiceId,
                amount: 75m,
                eventId: "evt_capture_fail_1",
                isAuthorizedOnly: false));

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));

        var failedRecord = new CrudResult<Payment>();
        failedRecord.AddErrorMessage("Simulated transient DB failure during capture transition.");

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock.Setup(p => p.GetPaymentByTransactionIdAsync("txn_capture_fail_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(authPayment);
        paymentServiceMock.Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedRecord);

        var securityMock = new Mock<IWebhookSecurityService>();
        securityMock.Setup(s => s.IsRateLimited(It.IsAny<string>(), It.IsAny<string>())).Returns(false);
        securityMock.Setup(s => s.HasBeenProcessedAsync("stripe", "evt_capture_fail_1", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        securityMock.Setup(s => s.TryMarkAsProcessingAsync("stripe", "evt_capture_fail_1", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var controller = new PaymentWebhookController(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            Mock.Of<IInvoiceService>(),
            securityMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"id":"evt_capture_fail_1"}"""));
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var actionResult = await controller.HandleWebhook("stripe", CancellationToken.None);

        var statusResult = actionResult.ShouldBeOfType<ObjectResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);

        securityMock.Verify(s => s.ClearProcessingMarker("stripe", "evt_capture_fail_1"), Times.Once);
        securityMock.Verify(s => s.MarkAsProcessed(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task S05_08_PayPalExpressCheckout_PendingCaptureReturnsPendingStatusNotFailed()
    {
        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"tok_pending","expires_in":3600}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get &&
                req.RequestUri.AbsolutePath.EndsWith("/v2/checkout/orders/ORDER_PENDING_1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "id": "ORDER_PENDING_1",
                          "intent": "CAPTURE",
                          "status": "APPROVED",
                          "purchase_units": [
                            {
                              "amount": { "currency_code": "GBP", "value": "50.00" }
                            }
                          ]
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath.Contains("/v2/checkout/orders/ORDER_PENDING_1/capture", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""
                        {
                          "id": "ORDER_PENDING_1",
                          "status": "COMPLETED",
                          "purchase_units": [
                            {
                              "payments": {
                                "captures": [
                                  {
                                    "id": "CAP_PENDING_1",
                                    "status": "PENDING",
                                    "amount": { "currency_code": "GBP", "value": "50.00" }
                                  }
                                ]
                              }
                            }
                          ]
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));

        var provider = new PayPalPaymentProvider(httpFactory.Object, null, NullLogger<PayPalPaymentProvider>.Instance);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "cid",
            ["clientSecret"] = "csec",
            ["webhookId"] = "WH-1"
        }, isTestMode: true));

        var sdkClient = new PaypalServerSdkClient.Builder()
            .ClientCredentialsAuth(new ClientCredentialsAuthModel.Builder("cid", "csec").Build())
            .Environment(PaypalServerSdk.Standard.Environment.Sandbox)
            .HttpClientConfig(cfg => cfg.HttpClientInstance(new HttpClient(handler, disposeHandler: false), overrideHttpClientConfiguration: false))
            .Build();
        provider.SetClientForTesting(sdkClient);

        var result = await provider.ProcessExpressCheckoutAsync(new ExpressCheckoutRequest
        {
            BasketId = Guid.NewGuid(),
            Amount = 50m,
            Currency = "GBP",
            MethodAlias = "paypal",
            PaymentToken = "ORDER_PENDING_1",
            CustomerData = new ExpressCheckoutCustomerData { Email = "buyer@example.com", FullName = "Buyer" }
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Pending);
        result.TransactionId.ShouldBe("CAP_PENDING_1");
        result.Amount.ShouldBe(50m);
    }

    [Fact]
    public async Task S05_09_ProcessRefundAsync_ReconcilesCleanlyWhenConcurrentWebhookInsertsSameRefundTransaction()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.TransactionId = "txn_orig_refund_race_1";
        payment.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var paymentFactory = _fixture.GetService<PaymentFactory>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var notificationMock = new Mock<IMerchelloNotificationPublisher>();

        const string sharedRefundTxId = "re_concurrent_webhook_001";

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsRefunds = true,
            SupportsPartialRefunds = true
        });
        providerMock
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (RefundRequest req, CancellationToken ct) =>
            {
                // Simulate a concurrent webhook inserting the refund row on another node before our write scope commits
                using var webhookScope = scopeProvider.CreateScope();
                await webhookScope.ExecuteWithContextAsync<bool>(async db =>
                {
                    var webhookRefund = paymentFactory.CreateRefund(
                        originalPayment: payment,
                        refundAmount: 40m,
                        reason: "Webhook refund",
                        transactionId: sharedRefundTxId,
                        currencyCode: invoice.CurrencyCode,
                        storeCurrencyCode: invoice.StoreCurrencyCode,
                        pricingExchangeRate: invoice.PricingExchangeRate,
                        isPartialRefund: true);
                    db.Payments.Add(webhookRefund);
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                webhookScope.Complete();

                return RefundResult.Successful(sharedRefundTxId, 40m);
            });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));

        var service = new PaymentService(
            providerManagerMock.Object,
            scopeProvider,
            paymentFactory,
            currencyService,
            notificationMock.Object,
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }),
            NullLogger<PaymentService>.Instance);

        var result = await service.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 40m,
            Reason = "Customer requested partial refund",
            IdempotencyKey = "idem_refund_race_001"
        });

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject!.TransactionId.ShouldBe(sharedRefundTxId);
        result.ResultObject.IdempotencyKey.ShouldBe("idem_refund_race_001");

        // Only 1 refund row must exist in DB, and duplicate PaymentRefundedNotification must be skipped
        _fixture.DbContext.ChangeTracker.Clear();
        var refunds = await _fixture.DbContext.Payments
            .Where(p => p.ParentPaymentId == payment.Id)
            .ToListAsync();
        refunds.Count.ShouldBe(1);

        notificationMock.Verify(
            n => n.PublishAsync(It.IsAny<PaymentRefundedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S05_10_PaymentLinks_BlockAuthorizedInvoiceAndDeactivateWhenAuthorizedCoversBalance()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 120m);
        var authPayment = dataBuilder.CreatePayment(invoice, amount: 120m);
        authPayment.TransactionId = "txn_auth_link_block_1";
        authPayment.CaptureStatus = PaymentCaptureStatus.Authorized;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsPaymentLinks = true
        });
        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock.Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));

        var linkService = new PaymentLinkService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            pmMock.Object,
            _paymentService,
            NullLogger<PaymentLinkService>.Instance);

        // 1. Creating a payment link for an already-authorized invoice MUST be rejected
        var createResult = await linkService.CreatePaymentLinkAsync(invoice.Id, "stripe", "admin");
        createResult.Success.ShouldBeFalse();
        createResult.Messages.ShouldContain(m => m.Message!.Contains("authorized", StringComparison.OrdinalIgnoreCase));
        providerMock.Verify(p => p.CreatePaymentLinkAsync(It.IsAny<PaymentLinkRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        // 2. PaymentLinkLifecycleHandler must deactivate an active link when an authorization covers BalanceDue
        var linkServiceMock = new Mock<IPaymentLinkService>();
        linkServiceMock.Setup(l => l.GetPaymentLinkForInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentLinkInfo { ProviderLinkId = "plink_123", PaymentUrl = "https://pay.example/123" });
        linkServiceMock.Setup(l => l.DeactivatePaymentLinkAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });

        var handler = new PaymentLinkLifecycleHandler(
            linkServiceMock.Object,
            _paymentService,
            NullLogger<PaymentLinkLifecycleHandler>.Instance);

        await handler.HandleAsync(new PaymentCreatedNotification(authPayment), CancellationToken.None);

        linkServiceMock.Verify(l => l.DeactivatePaymentLinkAsync(invoice.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task S05_11_PaymentDisputeOrderHoldHandler_PlacesAwaitingStockOrderOnHold()
    {
        var invoiceId = Guid.NewGuid();
        var awaitingStockOrderId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            Orders =
            [
                new Order { Id = awaitingStockOrderId, InvoiceId = invoiceId, Status = OrderStatus.AwaitingStock }
            ]
        };

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(i => i.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);
        invoiceServiceMock.Setup(i => i.UpdateOrderStatusAsync(It.IsAny<UpdateOrderStatusParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });

        var handler = new PaymentDisputeOrderHoldHandler(
            invoiceServiceMock.Object,
            NullLogger<PaymentDisputeOrderHoldHandler>.Instance);

        var payment = new Payment { Id = Guid.NewGuid(), InvoiceId = invoiceId };
        await handler.HandleAsync(
            new PaymentDisputeOpenedNotification(payment, "dp_awaiting_1", "chargeback", 100m),
            CancellationToken.None);

        invoiceServiceMock.Verify(
            i => i.UpdateOrderStatusAsync(
                It.Is<UpdateOrderStatusParameters>(p =>
                    p.OrderId == awaitingStockOrderId &&
                    p.NewStatus == OrderStatus.OnHold),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static string ComputeMollieSignature(string payload, string secret)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload));
        return $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static IHttpClientFactory CreateMockHttpClientFactory(
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler)
    {
        var client = new HttpClient(new DelegateHttpMessageHandler(handler));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);
        return factory.Object;
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return handler(request, body);
        }
    }
}
