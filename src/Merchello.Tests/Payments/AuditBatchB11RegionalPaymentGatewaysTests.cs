using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Core.Payments.Providers.Revolut;
using Merchello.Core.Payments.Providers.ShopPay;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

public class AuditBatchB11RegionalPaymentGatewaysTests
{
    private static ICurrencyService CreateCurrencyService() =>
        new CurrencyService(Options.Create(new Core.Shared.Models.MerchelloSettings { StoreCurrencyCode = "EUR" }));

    private static IHttpClientFactory CreateMockHttpClientFactory(
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler)
    {
        var messageHandler = new DelegateHttpMessageHandler(handler);
        var client = new HttpClient(messageHandler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);
        return factory.Object;
    }

    [Fact]
    public async Task S06_01_Buckaroo_NetsEasy_Kustom_And_Klarna_AppendInvoiceIdAndProviderToReturnAndCancelUrls()
    {
        var invoiceId = Guid.NewGuid();
        var bareReturn = "https://store.example/checkout/return";
        var bareCancel = "https://store.example/checkout/cancel";

        // 1. Buckaroo
        string? buckarooBody = null;
        using (var buckaroo = new BuckarooPaymentProvider(
            NullLogger<BuckarooPaymentProvider>.Instance,
            CreateCurrencyService(),
            CreateMockHttpClientFactory((_, body) =>
            {
                buckarooBody = body;
                return JsonResponse(new
                {
                    Key = "BRQ-1",
                    Status = new { Code = new { Code = 190 } },
                    RequiredAction = new { RedirectURL = "https://testcheckout.buckaroo.nl/redirect/1" }
                });
            })))
        {
            await buckaroo.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["websiteKey"] = "WK",
                ["secretKey"] = "SK"
            }));
            var res = await buckaroo.CreatePaymentSessionAsync(new PaymentRequest
            {
                InvoiceId = invoiceId,
                MethodAlias = "ideal",
                Amount = 25m,
                Currency = "EUR",
                ReturnUrl = bareReturn,
                CancelUrl = bareCancel
            });
            res.Success.ShouldBeTrue();
            using var doc = JsonDocument.Parse(buckarooBody!);
            doc.RootElement.GetProperty("ReturnURL").GetString().ShouldBe($"{bareReturn}?invoiceId={invoiceId}&provider=buckaroo");
            doc.RootElement.GetProperty("ReturnURLCancel").GetString().ShouldBe($"{bareCancel}?invoiceId={invoiceId}&provider=buckaroo");
        }

        // 2. Nets Easy
        string? netsBody = null;
        using (var nets = new NetsEasyPaymentProvider(
            NullLogger<NetsEasyPaymentProvider>.Instance,
            CreateCurrencyService(),
            CreateMockHttpClientFactory((_, body) =>
            {
                netsBody = body;
                return JsonResponse(new
                {
                    paymentId = "nets-pay-1",
                    hostedPaymentPageUrl = "https://test.checkout.dibspayment.eu/hpp/1"
                });
            })))
        {
            await nets.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["secretKey"] = "NETS_SECRET"
            }));
            var res = await nets.CreatePaymentSessionAsync(new PaymentRequest
            {
                InvoiceId = invoiceId,
                MethodAlias = "netseasy",
                Amount = 25m,
                Currency = "EUR",
                ReturnUrl = bareReturn,
                CancelUrl = bareCancel
            });
            res.Success.ShouldBeTrue();
            using var doc = JsonDocument.Parse(netsBody!);
            var checkout = doc.RootElement.GetProperty("checkout");
            checkout.GetProperty("returnUrl").GetString().ShouldBe($"{bareReturn}?invoiceId={invoiceId}&provider=nets-easy");
            checkout.GetProperty("cancelUrl").GetString().ShouldBe($"{bareCancel}?invoiceId={invoiceId}&provider=nets-easy");
        }

        // 3. Kustom
        var kustomBodies = new List<string>();
        using (var kustom = new KustomPaymentProvider(
            NullLogger<KustomPaymentProvider>.Instance,
            CreateCurrencyService(),
            CreateMockHttpClientFactory((req, body) =>
            {
                kustomBodies.Add(body ?? string.Empty);
                return req.RequestUri!.AbsolutePath.EndsWith("checkout/v3/orders", StringComparison.Ordinal)
                    ? JsonResponse(new { order_id = "kust-ord-1" })
                    : JsonResponse(new { session_id = "kust-hpp-1", redirect_url = "https://pay.playground.kustom.co/hpp/1" });
            })))
        {
            await kustom.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["username"] = "user",
                ["password"] = "pass"
            }));
            var res = await kustom.CreatePaymentSessionAsync(new PaymentRequest
            {
                InvoiceId = invoiceId,
                Amount = 25m,
                Currency = "SEK",
                ReturnUrl = bareReturn,
                CancelUrl = bareCancel
            });
            res.Success.ShouldBeTrue();
            using var orderDoc = JsonDocument.Parse(kustomBodies[0]);
            var confUrl = orderDoc.RootElement.GetProperty("merchant_urls").GetProperty("confirmation").GetString()!;
            confUrl.ShouldContain($"invoiceId={invoiceId}");
            confUrl.ShouldContain("provider=kustom");
            confUrl.ShouldContain("kustom_order_id={checkout.order.id}");

            using var hppDoc = JsonDocument.Parse(kustomBodies[1]);
            var hppUrls = hppDoc.RootElement.GetProperty("merchant_urls");
            hppUrls.GetProperty("success").GetString()!.ShouldContain($"invoiceId={invoiceId}");
            hppUrls.GetProperty("success").GetString()!.ShouldContain("provider=kustom");
            hppUrls.GetProperty("success").GetString()!.ShouldContain("kustomOrderId=kust-ord-1");
            hppUrls.GetProperty("cancel").GetString().ShouldBe($"{bareCancel}?invoiceId={invoiceId}&provider=kustom");
        }

        // 4. Klarna
        var klarnaBodies = new List<string>();
        using (var klarna = new KlarnaPaymentProvider(
            NullLogger<KlarnaPaymentProvider>.Instance,
            CreateCurrencyService(),
            CreateMockHttpClientFactory((req, body) =>
            {
                klarnaBodies.Add(body ?? string.Empty);
                return req.RequestUri!.AbsolutePath.EndsWith("payments/v1/sessions", StringComparison.Ordinal)
                    ? JsonResponse(new { session_id = "kl-sess-1", client_token = "tok" })
                    : JsonResponse(new { session_id = "kl-hpp-1", redirect_url = "https://pay.playground.klarna.com/hpp/1" });
            })))
        {
            await klarna.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["username"] = "user",
                ["password"] = "pass"
            }));
            var res = await klarna.CreatePaymentSessionAsync(new PaymentRequest
            {
                InvoiceId = invoiceId,
                Amount = 25m,
                Currency = "EUR",
                ReturnUrl = bareReturn,
                CancelUrl = bareCancel
            });
            res.Success.ShouldBeTrue();
            using var hppDoc = JsonDocument.Parse(klarnaBodies[1]);
            var hppUrls = hppDoc.RootElement.GetProperty("merchant_urls");
            var successUrl = hppUrls.GetProperty("success").GetString()!;
            successUrl.ShouldContain($"invoiceId={invoiceId}");
            successUrl.ShouldContain("provider=klarna");
            successUrl.ShouldContain("order_id={{order_id}}");
            hppUrls.GetProperty("cancel").GetString().ShouldBe($"{bareCancel}?invoiceId={invoiceId}&provider=klarna");
        }
    }

    [Fact]
    public async Task S06_02_Revolut_FailsClosedOnUnparseable2xxJson_AndGeneratesUniqueRefundFallbackIds()
    {
        var htmlResponseFactory = CreateMockHttpClientFactory((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>Proxy OK</body></html>", Encoding.UTF8, "text/html")
            });

        var revolutHtml = new RevolutPaymentProvider(
            NullLogger<RevolutPaymentProvider>.Instance,
            CreateCurrencyService(),
            htmlResponseFactory);
        await revolutHtml.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_sandbox_test",
            ["publicKey"] = "pk_sandbox_test"
        }));

        var cap = await revolutHtml.CapturePaymentAsync("ord_1", 10m, "GBP");
        cap.Success.ShouldBeFalse();

        var voidRes = await revolutHtml.VoidPaymentAsync("ord_1");
        voidRes.Success.ShouldBeFalse();

        var refRes = await revolutHtml.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "ord_1",
            Amount = 10m,
            CurrencyCode = "GBP"
        });
        refRes.Success.ShouldBeFalse();

        // Schema-mismatched JSON (id is int instead of string) also fails closed
        var badJsonFactory = CreateMockHttpClientFactory((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id": 123, "state": "failed"}""", Encoding.UTF8, "application/json")
            });

        var revolutBadJson = new RevolutPaymentProvider(
            NullLogger<RevolutPaymentProvider>.Instance,
            CreateCurrencyService(),
            badJsonFactory);
        await revolutBadJson.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_sandbox_test",
            ["publicKey"] = "pk_sandbox_test"
        }));

        (await revolutBadJson.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "ord_2",
            Amount = 10m,
            CurrencyCode = "GBP"
        })).Success.ShouldBeFalse();

        // Distinct partial refunds with omitted refundOrder.Id produce distinct RefundTransactionIds
        var okNoIdFactory = CreateMockHttpClientFactory((_, _) =>
            JsonResponse(new { state = "completed", order_amount = new { value = 500, currency = "GBP" } }));
        var revolutOkNoId = new RevolutPaymentProvider(
            NullLogger<RevolutPaymentProvider>.Instance,
            CreateCurrencyService(),
            okNoIdFactory);
        await revolutOkNoId.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_sandbox_test",
            ["publicKey"] = "pk_sandbox_test"
        }));

        var r1 = await revolutOkNoId.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "ord_partial",
            Amount = 5m,
            CurrencyCode = "GBP",
            IdempotencyKey = "idem-partial-1"
        });
        var r2 = await revolutOkNoId.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "ord_partial",
            Amount = 5m,
            CurrencyCode = "GBP",
            IdempotencyKey = "idem-partial-2"
        });
        r1.Success.ShouldBeTrue();
        r2.Success.ShouldBeTrue();
        r1.RefundTransactionId.ShouldNotBe(r2.RefundTransactionId);
    }

    [Fact]
    public async Task S06_03_KustomAndKlarna_ProcessWebhook_FailClosedOnLookupErrorOrCancelledOrder()
    {
        var invoiceId = Guid.NewGuid();
        var serverErrorFactory = CreateMockHttpClientFactory((_, _) =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error_code":"INTERNAL_ERROR"}""", Encoding.UTF8, "application/json")
            });

        var cancelledOrderFactory = CreateMockHttpClientFactory((_, _) =>
            JsonResponse(new
            {
                order_id = "ord_cancelled",
                status = "CANCELLED",
                purchase_currency = "EUR",
                order_amount = 5000,
                captured_amount = 0,
                merchant_reference1 = invoiceId.ToString("N")
            }));

        // Kustom: HTTP 500 -> Success == false; CANCELLED -> remapped to PaymentCancelled (never PaymentCompleted)
        using (var kustomErr = new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, CreateCurrencyService(), serverErrorFactory))
        {
            await kustomErr.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["username"] = "u",
                ["password"] = "p"
            }));
            var res = await kustomErr.ProcessWebhookAsync(
                JsonSerializer.Serialize(new { event_type = "CHECKOUT_COMPLETE", order_id = "ord_500", merchant_reference1 = invoiceId.ToString("N") }),
                new Dictionary<string, string>());
            res.Success.ShouldBeFalse();
        }

        using (var kustomCancelled = new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, CreateCurrencyService(), cancelledOrderFactory))
        {
            await kustomCancelled.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["username"] = "u",
                ["password"] = "p"
            }));
            var res = await kustomCancelled.ProcessWebhookAsync(
                JsonSerializer.Serialize(new { event_type = "CHECKOUT_COMPLETE", order_id = "ord_cancelled" }),
                new Dictionary<string, string>());
            res.EventType.ShouldNotBe(WebhookEventType.PaymentCompleted);
            res.EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        }

        // Klarna: HTTP 500 -> Success == false; CANCELLED -> remapped to PaymentCancelled (never PaymentCompleted)
        using (var klarnaErr = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, CreateCurrencyService(), serverErrorFactory))
        {
            await klarnaErr.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["username"] = "u",
                ["password"] = "p"
            }));
            var res = await klarnaErr.ProcessWebhookAsync(
                JsonSerializer.Serialize(new { event_type = "FRAUD_RISK_ACCEPTED", order_id = "ord_500" }),
                new Dictionary<string, string>());
            res.Success.ShouldBeFalse();
        }

        using (var klarnaCancelled = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, CreateCurrencyService(), cancelledOrderFactory))
        {
            await klarnaCancelled.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["username"] = "u",
                ["password"] = "p"
            }));
            var res = await klarnaCancelled.ProcessWebhookAsync(
                JsonSerializer.Serialize(new { event_type = "FRAUD_RISK_ACCEPTED", order_id = "ord_cancelled" }),
                new Dictionary<string, string>());
            res.EventType.ShouldNotBe(WebhookEventType.PaymentCompleted);
            res.EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        }
    }

    [Fact]
    public async Task S06_05_Klarna_ValidateWebhook_AcceptsRetriedOldEventAndIgnoresUnsignedTimestampHeader_ButRejectsForgedSignatureAndFutureTimestamp()
    {
        using var klarna = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, CreateCurrencyService());
        await klarna.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "u",
            ["password"] = "p",
            ["webhookSecret"] = "klarna-secret-1"
        }));

        var stalePayload = JsonSerializer.Serialize(new
        {
            event_type = "ORDER_CAPTURED",
            order_id = "kl_ord_stale",
            occurred_at = DateTimeOffset.UtcNow.AddMinutes(-15).ToString("O")
        });

        // (a) Klarna retries carry the identical body, so a validly signed event with an old occurred_at is a retried
        //     delivery and MUST be accepted (replay is handled by event-id dedupe, not by an age window)
        var noHeader = new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(stalePayload, "klarna-secret-1")
        };
        (await klarna.ValidateWebhookAsync(stalePayload, noHeader)).ShouldBeTrue();

        // (b) Klarna signs the raw request body only: an unsigned Klarna-Timestamp / Klarna-Webhook-Timestamp header
        //     (fresh or old) is not part of the scheme and cannot change the outcome of a validly signed webhook
        var freshHeader = new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(stalePayload, "klarna-secret-1"),
            ["Klarna-Timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()
        };
        (await klarna.ValidateWebhookAsync(stalePayload, freshHeader)).ShouldBeTrue();

        var oldHeader = new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(stalePayload, "klarna-secret-1"),
            ["Klarna-Webhook-Timestamp"] = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds().ToString()
        };
        (await klarna.ValidateWebhookAsync(stalePayload, oldHeader)).ShouldBeTrue();

        // (c) Forged signatures stay rejected: wrong secret, tampered body, and a signature over "{timestamp}.{body}"
        //     (not Klarna's documented scheme)
        var forgedSecret = new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(stalePayload, "not-the-klarna-secret")
        };
        (await klarna.ValidateWebhookAsync(stalePayload, forgedSecret)).ShouldBeFalse();

        var tamperedPayload = stalePayload.Replace("kl_ord_stale", "kl_ord_other", StringComparison.Ordinal);
        (await klarna.ValidateWebhookAsync(tamperedPayload, noHeader)).ShouldBeFalse();

        var freshTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var freshPayload = JsonSerializer.Serialize(new
        {
            event_type = "ORDER_CAPTURED",
            order_id = "kl_ord_fresh",
            occurred_at = DateTimeOffset.UtcNow.ToString("O")
        });
        var timestampBoundHeaders = new Dictionary<string, string>
        {
            ["Klarna-Webhook-Timestamp"] = freshTs,
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex($"{freshTs}.{freshPayload}", "klarna-secret-1")
        };
        (await klarna.ValidateWebhookAsync(freshPayload, timestampBoundHeaders)).ShouldBeFalse();

        // (d) Fresh event with a raw-body signature succeeds; a far-future occurred_at inside the signed body is rejected
        (await klarna.ValidateWebhookAsync(freshPayload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(freshPayload, "klarna-secret-1")
        })).ShouldBeTrue();

        var futurePayload = JsonSerializer.Serialize(new
        {
            event_type = "ORDER_CAPTURED",
            order_id = "kl_ord_future",
            occurred_at = DateTimeOffset.UtcNow.AddHours(1).ToString("O")
        });
        (await klarna.ValidateWebhookAsync(futurePayload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(futurePayload, "klarna-secret-1")
        })).ShouldBeFalse();
    }

    [Fact]
    public async Task S06_07_Buckaroo_ManualCapture_UsesAuthorizeActionForIndividualCardBrands()
    {
        string? capturedVisaBody = null;
        using var buckaroo = new BuckarooPaymentProvider(
            NullLogger<BuckarooPaymentProvider>.Instance,
            CreateCurrencyService(),
            CreateMockHttpClientFactory((_, body) =>
            {
                capturedVisaBody = body;
                return JsonResponse(new
                {
                    Key = "BRQ-VISA-AUTH-1",
                    Status = new { Code = new { Code = 190 } },
                    RequiredAction = new { RedirectURL = "https://testcheckout.buckaroo.nl/redirect/visa" }
                });
            }));

        await buckaroo.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "WK",
            ["secretKey"] = "SK",
            ["captureMode"] = "manual"
        }));

        var res = await buckaroo.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "visa",
            Amount = 80m,
            Currency = "EUR",
            ReturnUrl = "https://store.example/checkout/return",
            CancelUrl = "https://store.example/checkout/cancel"
        });

        res.Success.ShouldBeTrue();
        capturedVisaBody.ShouldNotBeNull();
        capturedVisaBody!.ShouldContain("\"Name\":\"visa\"");
        capturedVisaBody.ShouldContain("\"Action\":\"Authorize\"");
    }

    [Fact]
    public async Task S06_08_ShopPay_LiveMode_RejectsTestOrderWebhooks()
    {
        var shopPay = new ShopPayPaymentProvider(
            NullLogger<ShopPayPaymentProvider>.Instance,
            CreateCurrencyService());

        await shopPay.ConfigureAsync(new PaymentProviderConfiguration(
            new Dictionary<string, string>
            {
                ["shopDomain"] = "live-store.myshopify.com",
                ["storefrontAccessToken"] = "shpat_test",
                ["webhookSecret"] = "whsec_live"
            },
            isTestMode: false));

        var testOrderPayload = JsonSerializer.Serialize(new
        {
            id = 9001002003L,
            checkout_token = "chk_test_order",
            source_identifier = Guid.NewGuid().ToString(),
            total_price = "50.00",
            currency = "USD",
            test = true
        });

        var headers = new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "orders/paid",
            ["X-Shopify-Webhook-Id"] = "wh_test_1"
        };

        var result = await shopPay.ProcessWebhookAsync(testOrderPayload, headers);
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage!.ShouldContain("live mode", Case.Insensitive);
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return handler(request, body);
        }
    }
}
