using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Core.Payments.Providers.Opayo;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP6;

public class EuropeanPaymentProvidersTests
{
    private static CurrencyService CreateCurrencyService() =>
        new(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" }));

    private static IHttpClientFactory CreateMockHttpClientFactory(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new DelegateHttpMessageHandler(responder);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return factory.Object;
    }

    [Theory]
    [InlineData(Constants.PaymentProviders.Aliases.Buckaroo)]
    [InlineData(Constants.PaymentProviders.Aliases.NetsEasy)]
    [InlineData(Constants.PaymentProviders.Aliases.Opayo)]
    [InlineData(Constants.PaymentProviders.Aliases.Kustom)]
    [InlineData(Constants.PaymentProviders.Aliases.Klarna)]
    public void BrandLogoCatalog_ResolvesInlineSvgForAllFiveEuropeanGateways(string alias)
    {
        var svg = ProviderBrandLogoCatalog.GetPaymentProviderIconHtml(alias);
        svg.ShouldNotBeNullOrWhiteSpace();
        svg.ShouldContain("<svg");
    }

    [Fact]
    public async Task Buckaroo_SessionWebhookValidationAndRefund_WorkEndToEnd()
    {
        var invoiceId = Guid.NewGuid();
        var seenAuthHeaders = new List<string>();
        var httpFactory = CreateMockHttpClientFactory(req =>
        {
            if (req.Headers.Authorization != null)
            {
                seenAuthHeaders.Add(req.Headers.Authorization.ToString());
            }

            if (req.RequestUri!.AbsoluteUri.Contains("Transaction/Status/", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { Key = "BRQ-TX-1", Invoice = invoiceId.ToString("N"), Currency = "EUR", AmountDebit = 49.50m, Status = new { Code = new { Code = 190 } } });
            }

            return JsonResponse(new
            {
                Key = "BRQ-TX-1",
                Status = new { Code = new { Code = 190 } },
                RequiredAction = new { RedirectURL = "https://testcheckout.buckaroo.nl/html/redirect/123" }
            });
        });

        using var provider = new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        provider.Metadata.Alias.ShouldBe("buckaroo");
        provider.GetAvailablePaymentMethods().ShouldContain(m => m.Alias == "ideal");
        provider.GetAvailablePaymentMethods().ShouldContain(m => m.Alias == "bancontact");

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();
        fields.Single(f => f.Key == "secretKey").IsSensitive.ShouldBeTrue();

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "WEBKEY123",
            ["secretKey"] = "SUPERSECRET"
        }));

        var session = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "ideal",
            Amount = 49.50m,
            Currency = "EUR",
            ReturnUrl = "https://shop.test/return",
            CancelUrl = "https://shop.test/cancel"
        });

        session.Success.ShouldBeTrue();
        session.SessionId.ShouldBe("BRQ-TX-1");
        session.RedirectUrl.ShouldNotBeNull();
        session.RedirectUrl.ShouldContain("testcheckout.buckaroo.nl");
        seenAuthHeaders.ShouldContain(h => h.StartsWith("hmac WEBKEY123:", StringComparison.Ordinal));

        var status = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "buckaroo",
            SessionId = "BRQ-TX-1"
        });
        status.Success.ShouldBeTrue();
        status.Status.ShouldBe(PaymentResultStatus.Completed);

        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "buckaroo.transaction.190",
            InvoiceId = invoiceId,
            Amount = 49.50m,
            Currency = "EUR"
        });
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();
        (await provider.ValidateWebhookAsync(payload + " ", headers)).ShouldBeFalse();

        var webhookResult = await provider.ProcessWebhookAsync(payload, headers);
        webhookResult.Success.ShouldBeTrue();
        webhookResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        webhookResult.InvoiceId.ShouldBe(invoiceId);

        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "BRQ-TX-1",
            Amount = 10.00m,
            CurrencyCode = "EUR"
        });
        refund.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task NetsEasy_SessionWebhookValidationCaptureAndRefund_WorkEndToEnd()
    {
        var httpFactory = CreateMockHttpClientFactory(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/charges", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { chargeId = "chg_nets_1" });
            }
            if (path.EndsWith("/refunds", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { refundId = "ref_nets_1" });
            }
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(new
                {
                    payment = new
                    {
                        orderDetails = new { currency = "DKK" },
                        summary = new { chargedAmount = 19900 }
                    }
                });
            }

            return JsonResponse(new
            {
                paymentId = "nets_pay_1",
                hostedPaymentPageUrl = "https://test.checkout.dibspayment.eu/hosted/nets_pay_1"
            });
        });

        using var provider = new NetsEasyPaymentProvider(NullLogger<NetsEasyPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        provider.Metadata.Alias.ShouldBe("nets-easy");
        provider.GetAvailablePaymentMethods().ShouldContain(m => m.Alias == "dankort");
        provider.GetAvailablePaymentMethods().ShouldContain(m => m.Alias == "vipps");
        provider.GetAvailablePaymentMethods().ShouldContain(m => m.Alias == "mobilepay");
        provider.GetAvailablePaymentMethods().ShouldContain(m => m.Alias == "swish");

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "test-secret-key-abc",
            ["webhookSecret"] = "nets-webhook-token-99"
        }));

        var invoiceId = Guid.NewGuid();
        var session = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 199.00m,
            Currency = "DKK",
            ReturnUrl = "https://shop.dk/return",
            CancelUrl = "https://shop.dk/cancel"
        });
        session.Success.ShouldBeTrue();
        session.SessionId.ShouldBe("nets_pay_1");

        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "payment.charge.created.v2",
            InvoiceId = invoiceId,
            Amount = 199.00m,
            Currency = "DKK"
        });
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string> { ["Authorization"] = "wrong" })).ShouldBeFalse();

        var parsed = await provider.ProcessWebhookAsync(payload, headers);
        parsed.Success.ShouldBeTrue();
        parsed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        parsed.Amount.ShouldBe(199.00m);

        var capture = await provider.CapturePaymentAsync("nets_pay_1", 199.00m, "DKK");
        capture.Success.ShouldBeTrue();
        capture.TransactionId.ShouldBe("chg_nets_1");

        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "chg_nets_1",
            Amount = 50.00m,
            CurrencyCode = "DKK"
        });
        refund.Success.ShouldBeTrue();
        refund.RefundTransactionId.ShouldBe("ref_nets_1");
    }

    [Fact]
    public async Task Opayo_SessionWebhookValidationCaptureAndRefund_WorkEndToEnd()
    {
        var httpFactory = CreateMockHttpClientFactory(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("merchant-session-keys", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { merchantSessionKey = "MSK-OPAYO-1" });
            }
            if (path.EndsWith("/instructions", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { instructionType = "release" });
            }
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(new { transactionId = "opayo_tx_1", status = "Ok", currency = "GBP", amount = new { totalAmount = 2500 } });
            }

            return JsonResponse(new { transactionId = "opayo_ref_1", status = "Ok" });
        });

        using var provider = new OpayoPaymentProvider(NullLogger<OpayoPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        provider.Metadata.Alias.ShouldBe("opayo");

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "testvendor",
            ["integrationKey"] = "key1",
            ["integrationPassword"] = "pass1",
            ["webhookSecret"] = "opayo-secret"
        }));

        var invoiceId = Guid.NewGuid();
        var session = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 25.00m,
            Currency = "GBP",
            ReturnUrl = "https://shop.co.uk/return",
            CancelUrl = "https://shop.co.uk/cancel"
        });
        session.Success.ShouldBeTrue();
        session.SessionId.ShouldBe("MSK-OPAYO-1");

        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "opayo.transaction.ok",
            InvoiceId = invoiceId,
            Amount = 25.00m,
            Currency = "GBP"
        });
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string> { ["X-Opayo-Signature"] = "bad" })).ShouldBeFalse();

        var parsed = await provider.ProcessWebhookAsync(payload, headers);
        parsed.Success.ShouldBeTrue();
        parsed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        parsed.Amount.ShouldBe(25.00m);

        var capture = await provider.CapturePaymentAsync("opayo_tx_1", 25.00m, "GBP");
        capture.Success.ShouldBeTrue();

        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "opayo_tx_1",
            Amount = 10.00m,
            CurrencyCode = "GBP"
        });
        refund.Success.ShouldBeTrue();
        refund.RefundTransactionId.ShouldBe("opayo_ref_1");
    }

    [Fact]
    public async Task Kustom_AndStandaloneKlarna_SessionsWebhooksCapturesAndRefunds_WorkEndToEnd()
    {
        var httpFactory = CreateMockHttpClientFactory(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("checkout/v3/orders", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { order_id = "kustom_ord_1", redirect_url = "https://checkout.playground.kustom.co/kustom_ord_1" });
            }
            if (path.Contains("payments/v1/sessions", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { session_id = "klarna_sess_1", client_token = "eyJ_klarna_token" });
            }
            if (path.Contains("authorizations/", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { order_id = "klarna_ord_1", fraud_status = "ACCEPTED" });
            }

            var resp = JsonResponse(new { status = "CAPTURED", purchase_currency = "EUR", order_amount = 7500 });
            resp.Headers.Add("Capture-Id", "cap_1");
            resp.Headers.Add("Refund-Id", "ref_1");
            return resp;
        });

        // 1. Kustom
        using var kustom = new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        await kustom.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "PK123",
            ["password"] = "kustom-pass",
            ["region"] = "EU"
        }));

        var invoiceId = Guid.NewGuid();
        var kSession = await kustom.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 250.00m,
            Currency = "SEK",
            ReturnUrl = "https://shop.se/return",
            CancelUrl = "https://shop.se/cancel"
        });
        kSession.Success.ShouldBeTrue();
        kSession.SessionId.ShouldBe("kustom_ord_1");

        var (kPayload, kHeaders) = await kustom.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "CHECKOUT_COMPLETE",
            InvoiceId = invoiceId,
            Amount = 250.00m,
            Currency = "SEK"
        });
        (await kustom.ValidateWebhookAsync(kPayload, kHeaders)).ShouldBeTrue();
        (await kustom.ProcessWebhookAsync(kPayload, kHeaders)).EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        (await kustom.CapturePaymentAsync("kustom_ord_1", 250m, "SEK")).Success.ShouldBeTrue();
        (await kustom.RefundPaymentAsync(new RefundRequest { PaymentId = Guid.NewGuid(), TransactionId = "kustom_ord_1", Amount = 50m, CurrencyCode = "SEK" })).Success.ShouldBeTrue();

        // 2. Standalone Direct Klarna
        using var klarna = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        await klarna.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "PK999",
            ["password"] = "klarna-pass",
            ["region"] = "EU"
        }));

        var klSession = await klarna.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "klarna-pay-in-3",
            Amount = 75.00m,
            Currency = "EUR",
            ReturnUrl = "https://shop.de/return",
            CancelUrl = "https://shop.de/cancel"
        });
        klSession.Success.ShouldBeTrue();
        klSession.SessionId.ShouldBe("klarna_sess_1");
        klSession.ClientToken.ShouldBe("eyJ_klarna_token");

        var klProcess = await klarna.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "klarna",
            AuthorizationToken = "auth_tok_123",
            Amount = 75.00m,
            CurrencyCode = "EUR"
        });
        klProcess.Success.ShouldBeTrue();
        klProcess.TransactionId.ShouldBe("klarna_ord_1");
        klProcess.Status.ShouldBe(PaymentResultStatus.Authorized);

        var (klPayload, klHeaders) = await klarna.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "FRAUD_RISK_ACCEPTED",
            InvoiceId = invoiceId,
            Amount = 75.00m,
            Currency = "EUR"
        });
        (await klarna.ValidateWebhookAsync(klPayload, klHeaders)).ShouldBeTrue();
        (await klarna.ValidateWebhookAsync(klPayload, new Dictionary<string, string> { ["X-Klarna-Signature"] = "tampered" })).ShouldBeFalse();
        (await klarna.ProcessWebhookAsync(klPayload, klHeaders)).EventType.ShouldBe(WebhookEventType.PaymentCompleted);
    }

    private static HttpResponseMessage JsonResponse(object body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
