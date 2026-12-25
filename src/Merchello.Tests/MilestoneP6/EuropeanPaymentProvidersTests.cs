using System.Globalization;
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
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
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

    // =====================================================
    // Buckaroo
    // =====================================================

    [Fact]
    public async Task Buckaroo_CreditCardSessionCaptureRefundVoidAndHmacWebhook_FollowRealProtocol()
    {
        var invoiceId = Guid.NewGuid();
        var seenAuthHeaders = new List<string>();
        var seenRequests = new List<(string Method, string Uri, string? Body)>();

        var httpFactory = CreateMockHttpClientFactory((req, body) =>
        {
            if (req.Headers.Authorization != null)
            {
                seenAuthHeaders.Add(req.Headers.Authorization.ToString());
            }

            seenRequests.Add((req.Method.Method, req.RequestUri!.AbsoluteUri, body));

            if (req.RequestUri.AbsoluteUri.Contains("Transaction/Status/", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new
                {
                    Key = "BRQ-AUTH-1",
                    Invoice = invoiceId.ToString("N"),
                    ServiceCode = "mastercard",
                    Currency = "EUR",
                    AmountDebit = 49.50m,
                    Status = new { Code = new { Code = 190 } },
                    Services = new[] { new { Name = "mastercard", Action = "Authorize" } }
                });
            }

            if (body != null && body.Contains("\"Action\":\"Capture\"", StringComparison.Ordinal))
            {
                return JsonResponse(new { Key = "BRQ-CAP-1", Status = new { Code = new { Code = 190 } } });
            }

            if (body != null && body.Contains("\"Action\":\"Refund\"", StringComparison.Ordinal))
            {
                return JsonResponse(new { Key = "BRQ-REF-1", Status = new { Code = new { Code = 190 } } });
            }

            if (body != null && body.Contains("\"Action\":\"CancelAuthorize\"", StringComparison.Ordinal))
            {
                return JsonResponse(new { Key = "BRQ-VOID-1", Status = new { Code = new { Code = 190 } } });
            }

            return JsonResponse(new
            {
                Key = "BRQ-AUTH-1",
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
        fields.ShouldContain(f => f.Key == "captureMode");

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "WEBKEY123",
            ["secretKey"] = "SUPERSECRET",
            ["captureMode"] = "automatic"
        }));

        // 1. Credit card automatic session omits forced single-brand Services, sends ServicesSelectableByClient, and omits null PushURL
        var cardSession = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "creditcard",
            Amount = 49.50m,
            Currency = "EUR",
            ReturnUrl = "https://shop.test/return",
            CancelUrl = "https://shop.test/cancel",
            WebhookUrl = null
        });
        cardSession.Success.ShouldBeTrue();
        cardSession.SessionId.ShouldBe("BRQ-AUTH-1");
        seenAuthHeaders.ShouldContain(h => h.StartsWith("hmac WEBKEY123:", StringComparison.Ordinal));

        var cardBody = seenRequests.Last().Body!;
        cardBody.ShouldContain("\"ServicesSelectableByClient\":\"visa,mastercard,amex,maestro\"");
        cardBody.ShouldNotContain("\"Services\":");
        cardBody.ShouldNotContain("\"PushURL\"");

        // 2. Manual capture mode sends Action = Authorize on afterpay & includes PushURL when supplied
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "WEBKEY123",
            ["secretKey"] = "SUPERSECRET",
            ["captureMode"] = "manual"
        }));

        var afterpaySession = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "afterpay",
            Amount = 49.50m,
            Currency = "EUR",
            ReturnUrl = "https://shop.test/return",
            CancelUrl = "https://shop.test/cancel",
            WebhookUrl = "https://shop.test/umbraco/merchello/webhooks/payments/buckaroo"
        });
        afterpaySession.Success.ShouldBeTrue();
        var afterpayBody = seenRequests.Last().Body!;
        afterpayBody.ShouldContain("\"Name\":\"afterpay\"");
        afterpayBody.ShouldContain("\"Action\":\"Authorize\"");
        afterpayBody.ShouldContain("\"PushURL\":\"https://shop.test/umbraco/merchello/webhooks/payments/buckaroo\"");

        // 3. ProcessPaymentAsync recognizes Authorize transaction as Authorized (not Completed)
        var status = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "buckaroo",
            SessionId = "BRQ-AUTH-1"
        });
        status.Success.ShouldBeTrue();
        status.Status.ShouldBe(PaymentResultStatus.Authorized);
        status.Amount.ShouldBe(49.50m);

        // 4. Full capture (amount == null) resolves ServiceCode + Invoice + AmountDebit from GET status and replaces transaction ID
        var fullCapture = await provider.CapturePaymentAsync("BRQ-AUTH-1", amount: null);
        fullCapture.Success.ShouldBeTrue();
        fullCapture.TransactionId.ShouldBe("BRQ-CAP-1");
        fullCapture.AmountCaptured.ShouldBe(49.50m);
        fullCapture.ReplacePaymentTransactionId.ShouldBeTrue();
        var captureBody = seenRequests.Last().Body!;
        captureBody.ShouldContain($"\"Invoice\":\"{invoiceId:N}\"");
        captureBody.ShouldContain("\"OriginalTransactionKey\":\"BRQ-AUTH-1\"");
        captureBody.ShouldContain("\"Name\":\"mastercard\"");
        captureBody.ShouldContain("\"Action\":\"Capture\"");

        // 5. Refund resolves ServiceCode + Invoice from GET status and sends Services Refund action
        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "BRQ-AUTH-1",
            Amount = 10.00m,
            CurrencyCode = "EUR"
        });
        refund.Success.ShouldBeTrue();
        refund.RefundTransactionId.ShouldBe("BRQ-REF-1");
        refund.AmountRefunded.ShouldBe(10.00m);
        var refundBody = seenRequests.Last().Body!;
        refundBody.ShouldContain($"\"Invoice\":\"{invoiceId:N}\"");
        refundBody.ShouldContain("\"OriginalTransactionKey\":\"BRQ-AUTH-1\"");
        refundBody.ShouldContain("\"Name\":\"mastercard\"");
        refundBody.ShouldContain("\"Action\":\"Refund\"");

        // 6. VoidPaymentAsync resolves ServiceCode + Invoice + AmountDebit and sends CancelAuthorize with AmountCredit
        var voidResult = await provider.VoidPaymentAsync("BRQ-AUTH-1");
        voidResult.Success.ShouldBeTrue();
        var voidBody = seenRequests.Last().Body!;
        voidBody.ShouldContain($"\"Invoice\":\"{invoiceId:N}\"");
        voidBody.ShouldContain("\"AmountCredit\":49.5");
        voidBody.ShouldContain("\"Name\":\"mastercard\"");
        voidBody.ShouldContain("\"Action\":\"CancelAuthorize\"");

        // 7. Genuine Buckaroo HMAC Authorization header validation & rejection of weak raw-body fallback
        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "buckaroo.transaction.190",
            InvoiceId = invoiceId,
            Amount = 49.50m,
            Currency = "EUR"
        });
        headers["Authorization"].ShouldStartWith("hmac WEBKEY123:");
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();
        (await provider.ValidateWebhookAsync(payload + " ", headers)).ShouldBeFalse();

        // Weak X-Buckaroo-Signature raw hex fallback must be rejected
        var weakHeaders = new Dictionary<string, string>
        {
            ["X-Buckaroo-Signature"] = BuckarooPaymentProvider.ComputeHmacSha256Hex(payload, "SUPERSECRET")
        };
        (await provider.ValidateWebhookAsync(payload, weakHeaders)).ShouldBeFalse();

        // 8. ProcessWebhookAsync detects Authorize as IsAuthorizedOnly and filters RelatedTransactions by RelationType="refund"
        var authPush = JsonSerializer.Serialize(new
        {
            Transaction = new
            {
                Key = "BRQ-AUTH-1",
                Invoice = invoiceId.ToString("N"),
                Currency = "EUR",
                AmountDebit = 49.50m,
                Status = new { Code = new { Code = 190 } },
                Services = new[] { new { Name = "mastercard", Action = "Authorize" } }
            }
        });
        var authWebhook = await provider.ProcessWebhookAsync(authPush, headers);
        authWebhook.Success.ShouldBeTrue();
        authWebhook.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        authWebhook.IsAuthorizedOnly.ShouldBeTrue();

        var refundPush = JsonSerializer.Serialize(new
        {
            Transaction = new
            {
                Key = "BRQ-REF-1",
                Invoice = invoiceId.ToString("N"),
                Currency = "EUR",
                AmountCredit = 10.00m,
                Status = new { Code = new { Code = 190 } },
                RelatedTransactions = new[]
                {
                    new { RelationType = "fee", RelatedTransactionKey = "BRQ-FEE-WRONG" },
                    new { RelationType = "refund", RelatedTransactionKey = "BRQ-CAP-1" }
                }
            }
        });
        var refundWebhook = await provider.ProcessWebhookAsync(refundPush, headers);
        refundWebhook.Success.ShouldBeTrue();
        refundWebhook.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        refundWebhook.OriginalTransactionId.ShouldBe("BRQ-CAP-1");
    }

    // =====================================================
    // Nets Easy / Nexi
    // =====================================================

    [Fact]
    public async Task NetsEasy_SessionWebhooksFullCaptureRefundAndVoid_FollowRealProtocol()
    {
        var invoiceId = Guid.NewGuid();
        var seenRequests = new List<(string Method, string Path, string? Body, string? IdempotencyKey)>();

        var httpFactory = CreateMockHttpClientFactory((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var idem = req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null;
            seenRequests.Add((req.Method.Method, path, body, idem));

            if (path.EndsWith("/charges", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { chargeId = "chg_nets_1" });
            }

            if (path.EndsWith("/refunds", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { refundId = "ref_nets_1" });
            }

            if (path.EndsWith("/cancels", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Get)
            {
                if (path.Contains("nets_cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonResponse(new
                    {
                        payment = new
                        {
                            myReference = invoiceId.ToString("N"),
                            orderDetails = new { currency = "DKK", reference = invoiceId.ToString("N") },
                            summary = new { reservedAmount = 19900, chargedAmount = 0, cancelledAmount = 19900 }
                        }
                    });
                }

                return JsonResponse(new
                {
                    payment = new
                    {
                        myReference = invoiceId.ToString("N"),
                        orderDetails = new { currency = "DKK", reference = invoiceId.ToString("N") },
                        summary = new { reservedAmount = 19900, chargedAmount = 0, cancelledAmount = 0 },
                        charges = new[] { new { chargeId = "chg_nets_1", amount = 19900 } }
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
            ["webhookSecret"] = "NetsWebhookSecret1234",
            ["autoCharge"] = "false"
        }));

        // 1. Session sends myReference, itemized order.items, paymentMethodsConfiguration for MobilePay, and all webhooks
        var session = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "mobilepay",
            Amount = 199.00m,
            Currency = "DKK",
            ReturnUrl = "https://shop.dk/return",
            CancelUrl = "https://shop.dk/cancel",
            WebhookUrl = "https://shop.dk/umbraco/merchello/webhooks/payments/nets-easy",
            OrderLines =
            [
                new PaymentRequestLineItem
                {
                    Name = "Nordic Sweater",
                    Sku = "SWEAT-01",
                    Quantity = 1,
                    UnitPrice = 199.00m,
                    TotalAmount = 199.00m,
                    TaxAmount = 39.80m,
                    TaxRate = 25m
                }
            ]
        });
        session.Success.ShouldBeTrue();
        session.SessionId.ShouldBe("nets_pay_1");

        var createBody = seenRequests.Last().Body!;
        createBody.ShouldContain($"\"myReference\":\"{invoiceId:N}\"");
        createBody.ShouldContain("\"name\":\"MobilePay\"");
        createBody.ShouldContain("\"reference\":\"SWEAT-01\"");
        createBody.ShouldContain("payment.reservation.created.v2");
        createBody.ShouldContain("payment.charge.created.v2");
        createBody.ShouldContain("payment.charge.failed");
        createBody.ShouldContain("payment.refund.completed");
        createBody.ShouldContain("payment.cancel.created");

        // 2. Webhook handles string amount.amount, reservation.created.v2 (IsAuthorizedOnly), charge.failed, and GET fallback for invoiceId
        var reservationPayload = JsonSerializer.Serialize(new
        {
            id = "evt_res_1",
            @event = "payment.reservation.created.v2",
            data = new
            {
                paymentId = "nets_pay_1",
                amount = new { amount = "19900", currency = "DKK" }
            }
        });
        var authHeaders = new Dictionary<string, string> { ["Authorization"] = "NetsWebhookSecret1234" };
        (await provider.ValidateWebhookAsync(reservationPayload, authHeaders)).ShouldBeTrue();
        (await provider.ValidateWebhookAsync(reservationPayload, new Dictionary<string, string> { ["Authorization"] = "wrong" })).ShouldBeFalse();

        var reservationParsed = await provider.ProcessWebhookAsync(reservationPayload, authHeaders);
        reservationParsed.Success.ShouldBeTrue();
        reservationParsed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        reservationParsed.IsAuthorizedOnly.ShouldBeTrue();
        reservationParsed.Amount.ShouldBe(199.00m);
        reservationParsed.InvoiceId.ShouldBe(invoiceId);

        var failedPayload = JsonSerializer.Serialize(new
        {
            id = "evt_fail_1",
            @event = "payment.charge.failed",
            data = new
            {
                paymentId = "nets_pay_1",
                myReference = invoiceId.ToString("N"),
                amount = new { amount = "19900", currency = "DKK" }
            }
        });
        // The payment is still reserved, so only the attempt failed. "Notification sent when a charge attempt has failed":
        // https://developer.nexigroup.com/nexi-checkout/en-EU/api/webhooks/ (read 2026-12-24)
        var failedParsed = await provider.ProcessWebhookAsync(failedPayload, authHeaders);
        failedParsed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        failedParsed.IsAuthorizedOnly.ShouldBeTrue();

        var refundHookPayload = JsonSerializer.Serialize(new
        {
            id = "evt_ref_1",
            @event = "payment.refund.completed",
            data = new
            {
                paymentId = "nets_pay_1",
                chargeId = "chg_nets_1",
                refundId = "ref_nets_1",
                myReference = invoiceId.ToString("N"),
                amount = new { amount = 5000, currency = "DKK" }
            }
        });
        var refundParsed = await provider.ProcessWebhookAsync(refundHookPayload, authHeaders);
        refundParsed.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        refundParsed.TransactionId.ShouldBe("ref_nets_1");
        refundParsed.OriginalTransactionId.ShouldBe("nets_pay_1");

        // 3. ProcessPaymentAsync recognizes summary.cancelledAmount
        var cancelledStatus = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "nets-easy",
            SessionId = "nets_cancelled"
        });
        cancelledStatus.Status.ShouldBe(PaymentResultStatus.Cancelled);

        // 4. Full capture (amount == null) fetches remaining reserved amount, sends orderItems + Idempotency-Key, preserves paymentId
        var fullCapture = await provider.CapturePaymentAsync("nets_pay_1", amount: null);
        fullCapture.Success.ShouldBeTrue();
        fullCapture.TransactionId.ShouldBe("nets_pay_1");
        fullCapture.AmountCaptured.ShouldBe(199.00m);
        fullCapture.ReplacePaymentTransactionId.ShouldBeFalse();
        var captureReq = seenRequests.Last();
        captureReq.Body!.ShouldContain("\"orderItems\"");
        captureReq.Body!.ShouldContain("\"amount\":19900");
        captureReq.IdempotencyKey.ShouldNotBeNullOrWhiteSpace();

        // 5. Partial refund accepts paymentId (resolving chargeId from GET payment) and includes orderItems and caller's Idempotency-Key
        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "nets_pay_1",
            Amount = 50.00m,
            CurrencyCode = "DKK",
            IdempotencyKey = "idem-nets-ref-1"
        });
        refund.Success.ShouldBeTrue();
        refund.RefundTransactionId.ShouldBe("ref_nets_1");
        refund.AmountRefunded.ShouldBe(50.00m);
        var refundReq = seenRequests.Last();
        refundReq.Path.ShouldEndWith("/charges/chg_nets_1/refunds");
        refundReq.Body!.ShouldContain("\"orderItems\"");
        refundReq.Body!.ShouldContain("\"amount\":5000");
        refundReq.IdempotencyKey.ShouldBe("idem-nets-ref-1");

        // 6. VoidPaymentAsync fetches remaining reserved amount and posts to /cancels with Idempotency-Key
        var voidResult = await provider.VoidPaymentAsync("nets_pay_1");
        voidResult.Success.ShouldBeTrue();
        var cancelReq = seenRequests.Last();
        cancelReq.Path.ShouldEndWith("/payments/nets_pay_1/cancels");
        cancelReq.Body!.ShouldContain("\"amount\":19900");
        cancelReq.IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
    }

    // =====================================================
    // Opayo / Elavon Pi v1
    // =====================================================

    [Fact]
    public async Task Opayo_HostedFieldsDeferred3dsReleaseVoidAndRefund_FollowRealProtocol()
    {
        var invoiceId = Guid.NewGuid();
        var seenRequests = new List<(string Method, string Path, string? Body)>();
        var abortShouldFailWith422 = false;

        var httpFactory = CreateMockHttpClientFactory((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            seenRequests.Add((req.Method.Method, path, body));

            if (path.EndsWith("merchant-session-keys", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { merchantSessionKey = "MSK-OPAYO-1", expiry = "2099-01-01T00:00:00Z" });
            }

            if (path.EndsWith("/3d-secure-challenge", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new
                {
                    transactionId = "opayo_3ds_tx_1",
                    transactionType = "Payment",
                    vendorTxCode = $"{invoiceId:N}-abc1234",
                    status = "Ok",
                    currency = "GBP",
                    amount = new { totalAmount = 2500 }
                });
            }

            if (path.EndsWith("/instructions", StringComparison.OrdinalIgnoreCase))
            {
                if (abortShouldFailWith422 && body != null && body.Contains("\"abort\"", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage((HttpStatusCode)422)
                    {
                        Content = new StringContent("""{"description":"Abort only allowed for Deferred"}""", Encoding.UTF8, "application/json")
                    };
                }

                return JsonResponse(new { instructionType = "release", status = "Ok" });
            }

            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(new
                {
                    transactionId = "opayo_tx_1",
                    transactionType = "Deferred",
                    vendorTxCode = invoiceId.ToString("N"),
                    status = "Ok",
                    currency = "GBP",
                    amount = new { totalAmount = 2500 }
                });
            }

            if (body != null && body.Contains("\"transactionType\":\"Refund\"", StringComparison.Ordinal))
            {
                return JsonResponse(new { transactionId = "opayo_ref_1", status = "Ok" });
            }

            if (body != null && body.Contains("card_3ds_challenge", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        transactionId = "opayo_3ds_tx_1",
                        status = "3DAuth",
                        acsUrl = "https://acs.bank.test/challenge",
                        cReq = "eyJ0aHJlZURTU2VydmVyVHJhbnNJRCI6IjEyMyJ9"
                    }), Encoding.UTF8, "application/json")
                };
            }

            if (body != null && body.Contains("\"transactionType\":\"Deferred\"", StringComparison.Ordinal))
            {
                return JsonResponse(new
                {
                    transactionId = "opayo_def_1",
                    transactionType = "Deferred",
                    status = "Ok",
                    currency = "GBP",
                    amount = new { totalAmount = 2500 }
                });
            }

            return JsonResponse(new
            {
                transactionId = "opayo_tx_1",
                transactionType = "Payment",
                status = "Ok",
                currency = "GBP",
                amount = new { totalAmount = 2500 }
            });
        });

        using var provider = new OpayoPaymentProvider(NullLogger<OpayoPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        provider.Metadata.Alias.ShouldBe("opayo");
        provider.Metadata.RequiresWebhook.ShouldBeFalse();

        var methods = provider.GetAvailablePaymentMethods();
        methods.Count.ShouldBe(1);
        methods[0].Alias.ShouldBe("opayo");
        methods[0].IntegrationType.ShouldBe(PaymentIntegrationType.HostedFields);

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "testvendor",
            ["integrationKey"] = "key1",
            ["integrationPassword"] = "pass1",
            ["captureMode"] = "Deferred"
        }));

        // 1. CreatePaymentSessionAsync returns HostedFields with MSK + adapter + SDK URL + SdkConfiguration
        var session = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 25.00m,
            Currency = "GBP",
            ReturnUrl = "https://shop.co.uk/return",
            CancelUrl = "https://shop.co.uk/cancel"
        });
        session.Success.ShouldBeTrue();
        session.IntegrationType.ShouldBe(PaymentIntegrationType.HostedFields);
        session.SessionId.ShouldBe("MSK-OPAYO-1");
        session.ClientToken.ShouldBe("MSK-OPAYO-1");
        session.AdapterUrl.ShouldBe("/App_Plugins/Merchello/js/checkout/adapters/opayo-payment-adapter.js");
        session.JavaScriptSdkUrl.ShouldBe("https://assets.opayo.cloud/assets/js/opayo-1.2.40.js");
        session.SdkConfiguration.ShouldNotBeNull();
        session.SdkConfiguration!["merchantSessionKey"].ShouldBe("MSK-OPAYO-1");
        session.SdkConfiguration["restHost"].ShouldBe("https://sandbox.opayo.eu.elavon.com/");

        // 2. ProcessPaymentAsync with PaymentMethodToken in Deferred mode posts POST /transactions and returns Authorized (NOT Completed)
        var deferredResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "opayo",
            SessionId = "MSK-OPAYO-1",
            PaymentMethodToken = "card_tok_1",
            Amount = 25.00m,
            CurrencyCode = "GBP",
            CustomerName = "Jane Doe",
            FormData = new Dictionary<string, string>
            {
                ["billingAddress1"] = "10 Downing Street",
                ["billingCity"] = "London",
                ["billingPostalCode"] = "SW1A 2AA",
                ["billingCountryCode"] = "GB",
                ["browserColorDepth"] = "30",
                ["browserScreenHeight"] = "1080",
                ["browserScreenWidth"] = "1920",
                ["browserTZ"] = "0",
                ["browserLanguage"] = "en-GB"
            }
        });
        deferredResult.Success.ShouldBeTrue();
        deferredResult.TransactionId.ShouldBe("opayo_def_1");
        deferredResult.Status.ShouldBe(PaymentResultStatus.Authorized);
        var txPostBody = seenRequests.Last().Body!;
        txPostBody.ShouldContain("\"transactionType\":\"Deferred\"");
        txPostBody.ShouldContain("\"cardIdentifier\":\"card_tok_1\"");
        txPostBody.ShouldContain("\"browserColorDepth\":\"24\"");

        // 3. ProcessPaymentAsync handles 3DAuth -> RequiresAction and 3DS challenge completion
        var threeDsResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "opayo",
            SessionId = "MSK-OPAYO-1",
            PaymentMethodToken = "card_3ds_challenge",
            Amount = 25.00m,
            CurrencyCode = "GBP"
        });
        threeDsResult.Success.ShouldBeFalse();
        threeDsResult.Status.ShouldBe(PaymentResultStatus.RequiresAction);
        threeDsResult.ActionRequired.ShouldNotBeNull();
        threeDsResult.ActionRequired!.ChallengeUrl.ShouldBe("https://acs.bank.test/challenge");
        threeDsResult.ActionRequired.ChallengeData!["creq"].ShouldBe("eyJ0aHJlZURTU2VydmVyVHJhbnNJRCI6IjEyMyJ9");

        var challengeDone = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "opayo",
            PaymentMethodToken = "card_3ds_challenge",
            Amount = 25.00m,
            CurrencyCode = "GBP",
            FormData = new Dictionary<string, string>
            {
                ["cRes"] = "eyJ0cmFuc1N0YXR1cyI6IlkifQ==",
                ["transactionId"] = "opayo_3ds_tx_1"
            }
        });
        challengeDone.Success.ShouldBeTrue();
        challengeDone.Status.ShouldBe(PaymentResultStatus.Completed);
        seenRequests.Last().Path.ShouldEndWith("/transactions/opayo_3ds_tx_1/3d-secure-challenge");

        // 4. Full release (amount == null) omits amount on release instruction and resolves amount from GET
        var fullRelease = await provider.CapturePaymentAsync("opayo_tx_1", amount: null);
        fullRelease.Success.ShouldBeTrue();
        fullRelease.AmountCaptured.ShouldBe(25.00m);
        var releaseBody = seenRequests.Last().Body!;
        releaseBody.ShouldContain("\"instructionType\":\"release\"");
        releaseBody.ShouldNotContain("\"amount\"");

        // 5. Partial release sends amount in minor units
        var partialRelease = await provider.CapturePaymentAsync("opayo_tx_1", 12.50m, "GBP");
        partialRelease.Success.ShouldBeTrue();
        partialRelease.AmountCaptured.ShouldBe(12.50m);
        seenRequests.Last().Body!.ShouldContain("\"amount\":1250");

        // 6. VoidPaymentAsync sends abort and falls back to void if Opayo rejects abort on non-Deferred transaction
        var abortResult = await provider.VoidPaymentAsync("opayo_def_1");
        abortResult.Success.ShouldBeTrue();
        seenRequests.Last().Body!.ShouldContain("\"instructionType\":\"abort\"");

        abortShouldFailWith422 = true;
        var voidFallbackResult = await provider.VoidPaymentAsync("opayo_tx_1");
        voidFallbackResult.Success.ShouldBeTrue();
        seenRequests.Last().Body!.ShouldContain("\"instructionType\":\"void\"");

        // 7. Refund includes mandatory currency (even when omitted on request, resolved via GET)
        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "opayo_tx_1",
            Amount = 10.00m,
            CurrencyCode = null
        });
        refund.Success.ShouldBeTrue();
        refund.RefundTransactionId.ShouldBe("opayo_ref_1");
        refund.AmountRefunded.ShouldBe(10.00m);
        var refundBody = seenRequests.Last().Body!;
        refundBody.ShouldContain("\"currency\":\"GBP\"");
        refundBody.ShouldContain("\"amount\":1000");

        // 8. Webhooks cleanly return false (synchronous Pi v1 provider)
        (await provider.ValidateWebhookAsync("{}", new Dictionary<string, string>())).ShouldBeFalse();
    }

    // =====================================================
    // Kustom (formerly Klarna Checkout v3)
    // =====================================================

    [Fact]
    public async Task Kustom_SingleHostHppStandardWebhooksAcknowledgeCaptureAndVoid_FollowRealProtocol()
    {
        var invoiceId = Guid.NewGuid();
        var seenRequests = new List<(string Method, string Uri, string? Body, string? IdempotencyKey)>();
        var returnHppRedirect = true;

        var httpFactory = CreateMockHttpClientFactory((req, body) =>
        {
            var idem = req.Headers.TryGetValues("Kustom-Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null;
            seenRequests.Add((req.Method.Method, req.RequestUri!.AbsoluteUri, body, idem));

            var path = req.RequestUri.AbsolutePath;
            if (path.Contains("checkout/v3/orders", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { order_id = "kustom_ord_1", html_snippet = "<div>kustom</div>" });
            }

            if (path.Contains("hpp/v1/sessions", StringComparison.OrdinalIgnoreCase))
            {
                return returnHppRedirect
                    ? JsonResponse(new { session_id = "hpp_k_1", redirect_url = "https://pay.playground.kustom.co/hpp_k_1" })
                    : JsonResponse(new { session_id = "hpp_k_2" });
            }

            if (path.EndsWith("/acknowledge", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (path.EndsWith("/captures", StringComparison.OrdinalIgnoreCase))
            {
                var capResp = new HttpResponseMessage(HttpStatusCode.Created);
                capResp.Headers.Add("Capture-Id", "k_cap_1");
                return capResp;
            }

            if (path.EndsWith("/refunds", StringComparison.OrdinalIgnoreCase))
            {
                var refResp = new HttpResponseMessage(HttpStatusCode.Created);
                refResp.Headers.Add("Refund-Id", "k_ref_1");
                return refResp;
            }

            return JsonResponse(new
            {
                order_id = "kustom_ord_1",
                status = "AUTHORIZED",
                merchant_reference1 = invoiceId.ToString("N"),
                purchase_currency = "EUR",
                order_amount = 12000,
                captured_amount = 0,
                remaining_authorized_amount = 12000
            });
        });

        using var kustom = new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        var fields = (await kustom.GetConfigurationFieldsAsync()).ToList();
        fields.ShouldNotContain(f => f.Key == "region");

        var whsecSecret = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes("kustom-standard-webhook-secret-32b"));
        await kustom.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "PK123",
            ["password"] = "kustom-pass",
            ["region"] = "NA", // Legacy config value must still route to api.playground.kustom.co (never api-na.kustom.co)
            ["webhookSecret"] = whsecSecret
        }));

        // 1. Session uses single Kustom host, valid NL/EUR/nl-NL tuple, itemized lines, and chains HPP for redirect_url
        var kSession = await kustom.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 120.00m,
            Currency = "EUR",
            BillingCountryCode = "NL",
            Locale = "nl-NL",
            TaxAmount = 20.83m,
            ReturnUrl = "https://shop.nl/return",
            CancelUrl = "https://shop.nl/cancel",
            WebhookUrl = "https://shop.nl/umbraco/merchello/webhooks/payments/kustom",
            OrderLines =
            [
                new PaymentRequestLineItem
                {
                    Name = "Dutch Bicycle Bell",
                    Sku = "BELL-NL",
                    Quantity = 2,
                    UnitPrice = 60.00m,
                    TotalAmount = 120.00m,
                    TaxAmount = 20.83m,
                    TaxRate = 21m
                }
            ]
        });
        kSession.Success.ShouldBeTrue();
        kSession.SessionId.ShouldBe("kustom_ord_1");
        kSession.RedirectUrl.ShouldBe("https://pay.playground.kustom.co/hpp_k_1");

        seenRequests.ShouldAllBe(r => r.Uri.StartsWith("https://api.playground.kustom.co/", StringComparison.Ordinal));
        var checkoutOrderReq = seenRequests.First(r => r.Uri.Contains("checkout/v3/orders"));
        checkoutOrderReq.Body!.ShouldContain("\"purchase_country\":\"NL\"");
        checkoutOrderReq.Body!.ShouldContain("\"locale\":\"nl-NL\"");
        checkoutOrderReq.Body!.ShouldContain("\"order_tax_amount\":2083");
        checkoutOrderReq.Body!.ShouldContain("\"reference\":\"BELL-NL\"");

        var hppReq = seenRequests.First(r => r.Uri.Contains("hpp/v1/sessions"));
        hppReq.Body!.ShouldContain("\"payment_session_url\":\"https://api.playground.kustom.co/checkout/v3/orders/kustom_ord_1\"");

        // 2. Fails cleanly if HPP omits redirect_url (never bounces back to ReturnUrl)
        returnHppRedirect = false;
        var failedSession = await kustom.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 120.00m,
            Currency = "EUR",
            ReturnUrl = "https://shop.nl/return",
            CancelUrl = "https://shop.nl/cancel"
        });
        failedSession.Success.ShouldBeFalse();
        failedSession.RedirectUrl.ShouldBeNull();
        returnHppRedirect = true;

        // 3. Standard Webhooks signature validation (whsec_ base64, replay check, rejects legacy X-Kustom-Signature)
        var (kPayload, kHeaders) = await kustom.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "CHECKOUT_COMPLETE",
            TransactionId = "kustom_ord_1",
            InvoiceId = invoiceId,
            Amount = 120.00m,
            Currency = "EUR"
        });
        kHeaders.ShouldContainKey("webhook-id");
        kHeaders.ShouldContainKey("webhook-timestamp");
        kHeaders["webhook-signature"].ShouldStartWith("v1,");
        (await kustom.ValidateWebhookAsync(kPayload, kHeaders)).ShouldBeTrue();

        var staleHeaders = new Dictionary<string, string>(kHeaders, StringComparer.OrdinalIgnoreCase)
        {
            ["webhook-timestamp"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
        };
        (await kustom.ValidateWebhookAsync(kPayload, staleHeaders)).ShouldBeFalse();

        var legacyHeaders = new Dictionary<string, string>
        {
            ["X-Kustom-Signature"] = KustomPaymentProvider.ComputeHmacSha256Hex(kPayload, whsecSecret)
        };
        (await kustom.ValidateWebhookAsync(kPayload, legacyHeaders)).ShouldBeFalse();

        // 4. ProcessWebhookAsync fetches order and marks AUTHORIZED as IsAuthorizedOnly = true. It does not acknowledge yet:
        // "acknowledge it, which tells Kustom you have the order and ends the retry schedule", so it must be on record by then.
        // https://docs.kustom.co/checkout/integrate/confirmation-and-push.md (read 2026-12-24)
        var webhookResult = await kustom.ProcessWebhookAsync(kPayload, kHeaders);
        webhookResult.Success.ShouldBeTrue();
        webhookResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        webhookResult.IsAuthorizedOnly.ShouldBeTrue();
        webhookResult.Amount.ShouldBe(120.00m);
        seenRequests.ShouldNotContain(r => r.Uri.EndsWith("/acknowledge", StringComparison.Ordinal));
        await kustom.AcknowledgePaymentAsync("kustom_ord_1");
        seenRequests.ShouldContain(r => r.Uri.EndsWith("/ordermanagement/v1/orders/kustom_ord_1/acknowledge", StringComparison.Ordinal));

        // 5. Full capture (amount == null) fetches remaining_authorized_amount, sends Kustom-Idempotency-Key, preserves order_id
        var capture = await kustom.CapturePaymentAsync("kustom_ord_1", amount: null);
        capture.Success.ShouldBeTrue();
        capture.AmountCaptured.ShouldBe(120.00m);
        capture.ReplacePaymentTransactionId.ShouldBeFalse();
        var capReq = seenRequests.Last();
        capReq.Body!.ShouldContain("\"captured_amount\":12000");
        capReq.IdempotencyKey.ShouldNotBeNullOrWhiteSpace();

        // 6. VoidPaymentAsync posts to /cancel with Kustom-Idempotency-Key
        var voidResult = await kustom.VoidPaymentAsync("kustom_ord_1");
        voidResult.Success.ShouldBeTrue();
        seenRequests.Last().Uri.ShouldEndWith("/ordermanagement/v1/orders/kustom_ord_1/cancel");
        seenRequests.Last().IdempotencyKey.ShouldNotBeNullOrWhiteSpace();

        // 7. Refund sends Kustom-Idempotency-Key
        var refund = await kustom.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "kustom_ord_1",
            Amount = 50.00m,
            CurrencyCode = "EUR",
            IdempotencyKey = "idem-kustom-ref-1"
        });
        refund.Success.ShouldBeTrue();
        seenRequests.Last().IdempotencyKey.ShouldBe("idem-kustom-ref-1");
    }

    // =====================================================
    // Klarna Payments Direct v1
    // =====================================================

    [Fact]
    public async Task Klarna_HppKlarnaSignatureFraudFetchFullCaptureAndVoid_FollowRealProtocol()
    {
        var invoiceId = Guid.NewGuid();
        var seenRequests = new List<(string Method, string Path, string? Body, string? IdempotencyKey)>();
        var orderStatus = "AUTHORIZED";

        var httpFactory = CreateMockHttpClientFactory((req, body) =>
        {
            var idem = req.Headers.TryGetValues("Klarna-Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null;
            var path = req.RequestUri!.AbsolutePath;
            seenRequests.Add((req.Method.Method, path, body, idem));

            if (path.Contains("payments/v1/sessions", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new
                {
                    session_id = "klarna_sess_1",
                    client_token = "eyJ_klarna_token",
                    payment_method_categories = new[] { new { identifier = "pay_over_time" } }
                });
            }

            if (path.Contains("hpp/v1/sessions", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { session_id = "hpp_kl_1", redirect_url = "https://pay.playground.klarna.com/hpp_kl_1" });
            }

            if (path.Contains("authorizations/", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { order_id = "klarna_ord_1", fraud_status = "ACCEPTED" });
            }

            if (path.EndsWith("/captures", StringComparison.OrdinalIgnoreCase))
            {
                var capResp = new HttpResponseMessage(HttpStatusCode.Created);
                capResp.Headers.Add("Capture-Id", "kl_cap_1");
                return capResp;
            }

            if (path.EndsWith("/refunds", StringComparison.OrdinalIgnoreCase))
            {
                var refResp = new HttpResponseMessage(HttpStatusCode.Created);
                refResp.Headers.Add("Refund-Id", "kl_ref_1");
                return refResp;
            }

            if (path.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse(new
            {
                order_id = "klarna_ord_1",
                status = orderStatus,
                merchant_reference1 = invoiceId.ToString("N"),
                purchase_currency = "EUR",
                order_amount = 7500,
                captured_amount = orderStatus == "CAPTURED" ? 7500 : 0,
                remaining_authorized_amount = orderStatus == "CAPTURED" ? 0 : 7500,
                refunded_amount = 0
            });
        });

        using var klarna = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        await klarna.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "PK999",
            ["password"] = "klarna-pass",
            ["region"] = "EU",
            ["webhookSecret"] = "secret-active,secret-previous",
            ["autoCapture"] = "false"
        }));

        // 1. Session chains Payments v1 session -> HPP v1 session with category + PLACE_ORDER + {{order_id}}
        var klSession = await klarna.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "klarna-pay-in-3",
            Amount = 75.00m,
            Currency = "EUR",
            BillingCountryCode = "DE",
            Locale = "de-DE",
            TaxAmount = 11.97m,
            ReturnUrl = "https://shop.de/return",
            CancelUrl = "https://shop.de/cancel",
            WebhookUrl = "https://shop.de/umbraco/merchello/webhooks/payments/klarna",
            OrderLines =
            [
                new PaymentRequestLineItem
                {
                    Name = "Berlin Coffee Grinder",
                    Sku = "GRIND-DE",
                    Quantity = 1,
                    UnitPrice = 75.00m,
                    TotalAmount = 75.00m,
                    TaxAmount = 11.97m,
                    TaxRate = 19m
                }
            ]
        });
        klSession.Success.ShouldBeTrue();
        klSession.SessionId.ShouldBe("klarna_sess_1");
        klSession.ClientToken.ShouldBe("eyJ_klarna_token");
        klSession.RedirectUrl.ShouldBe("https://pay.playground.klarna.com/hpp_kl_1");

        var paySessReq = seenRequests.First(r => r.Path.Contains("payments/v1/sessions"));
        paySessReq.Body!.ShouldContain("\"purchase_country\":\"DE\"");
        paySessReq.Body!.ShouldContain("\"locale\":\"de-DE\"");
        paySessReq.Body!.ShouldContain("\"order_tax_amount\":1197");

        var hppReq = seenRequests.First(r => r.Path.Contains("hpp/v1/sessions"));
        hppReq.Body!.ShouldContain("\"place_order_mode\":\"PLACE_ORDER\"");
        hppReq.Body!.ShouldContain("\"payment_method_category\":\"PAY_OVER_TIME\"");
        hppReq.Body!.ShouldContain("order_id={{order_id}}");
        hppReq.Body!.ShouldContain("\"status_update\":\"https://shop.de/umbraco/merchello/webhooks/payments/klarna?invoice=");

        // 2. Authorization token order placement includes merchant_urls, order_tax_amount, and order_lines
        var klProcess = await klarna.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "klarna",
            AuthorizationToken = "auth_tok_123",
            Amount = 75.00m,
            CurrencyCode = "EUR",
            ReturnUrl = "https://shop.de/return",
            Metadata = new Dictionary<string, string> { ["notificationUrl"] = "https://shop.de/webhook" }
        });
        klProcess.Success.ShouldBeTrue();
        klProcess.TransactionId.ShouldBe("klarna_ord_1");
        klProcess.Status.ShouldBe(PaymentResultStatus.Authorized);
        var orderReq = seenRequests.Last();
        orderReq.Body!.ShouldContain("\"merchant_urls\"");
        orderReq.Body!.ShouldContain("\"order_tax_amount\":0");
        orderReq.Body!.ShouldContain("\"order_lines\"");

        // 3. HPP return order_id status lookup maps AUTHORIZED, CAPTURED, PENDING, and CANCELLED/EXPIRED -> Failed
        var authLookup = await klarna.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "klarna",
            SessionId = "klarna_sess_1",
            RedirectParams = new Dictionary<string, string> { ["order_id"] = "klarna_ord_1" },
            CurrencyCode = "EUR"
        });
        authLookup.Status.ShouldBe(PaymentResultStatus.Authorized);

        orderStatus = "CANCELLED";
        var cancelledLookup = await klarna.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "klarna",
            RedirectParams = new Dictionary<string, string> { ["order_id"] = "klarna_ord_1" },
            CurrencyCode = "EUR"
        });
        cancelledLookup.Status.ShouldBe(PaymentResultStatus.Failed);
        orderStatus = "AUTHORIZED";

        // 4. Klarna-Signature validation (including rotated key support & rejecting invented X-Klarna-Signature)
        var fraudMinimalPayload = JsonSerializer.Serialize(new
        {
            event_type = "FRAUD_RISK_ACCEPTED",
            order_id = "klarna_ord_1"
        });
        var validHeaders = new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(fraudMinimalPayload, "secret-previous")
        };
        (await klarna.ValidateWebhookAsync(fraudMinimalPayload, validHeaders)).ShouldBeTrue();

        var inventedHeader = new Dictionary<string, string>
        {
            ["X-Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(fraudMinimalPayload, "secret-active")
        };
        (await klarna.ValidateWebhookAsync(fraudMinimalPayload, inventedHeader)).ShouldBeFalse();

        // 5. FRAUD_RISK_ACCEPTED fetches order from Order Management API & sets IsAuthorizedOnly = true when AUTHORIZED
        var fraudResult = await klarna.ProcessWebhookAsync(fraudMinimalPayload, validHeaders);
        fraudResult.Success.ShouldBeTrue();
        fraudResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        fraudResult.InvoiceId.ShouldBe(invoiceId);
        fraudResult.Amount.ShouldBe(75.00m);
        fraudResult.CurrencyCode.ShouldBe("EUR");
        fraudResult.IsAuthorizedOnly.ShouldBeTrue();

        // 6. HPP status_update handling
        var hppCancelledPayload = JsonSerializer.Serialize(new { session_id = "hpp_kl_1", order_id = "klarna_ord_1", status = "EXPIRED" });
        var hppCancelled = await klarna.ProcessWebhookAsync(hppCancelledPayload, validHeaders);
        hppCancelled.EventType.ShouldBe(WebhookEventType.PaymentCancelled);

        // 7. Full capture (amount == null) resolves remaining_authorized_amount, sends Klarna-Idempotency-Key, preserves order_id
        var fullCapture = await klarna.CapturePaymentAsync("klarna_ord_1", amount: null);
        fullCapture.Success.ShouldBeTrue();
        fullCapture.AmountCaptured.ShouldBe(75.00m);
        fullCapture.ReplacePaymentTransactionId.ShouldBeFalse();
        seenRequests.Last().Body!.ShouldContain("\"captured_amount\":7500");
        seenRequests.Last().IdempotencyKey.ShouldNotBeNullOrWhiteSpace();

        // 8. VoidPaymentAsync posts to /cancel with Klarna-Idempotency-Key
        var voidResult = await klarna.VoidPaymentAsync("klarna_ord_1");
        voidResult.Success.ShouldBeTrue();
        seenRequests.Last().Path.ShouldEndWith("/ordermanagement/v1/orders/klarna_ord_1/cancel");
        seenRequests.Last().IdempotencyKey.ShouldNotBeNullOrWhiteSpace();

        // 9. Full refund (Amount == null) fetches captured amount & sends Klarna-Idempotency-Key
        orderStatus = "CAPTURED";
        var fullRefund = await klarna.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "klarna_ord_1",
            Amount = null,
            CurrencyCode = null,
            IdempotencyKey = "idem-klarna-ref-1"
        });
        fullRefund.Success.ShouldBeTrue();
        fullRefund.AmountRefunded.ShouldBe(75.00m);
        seenRequests.Last().Body!.ShouldContain("\"refunded_amount\":7500");
        seenRequests.Last().IdempotencyKey.ShouldBe("idem-klarna-ref-1");
    }

    [Fact]
    public async Task Opayo_ThreeDsChallengeCompletion_EnforcesVendorTxCodeCurrencyAmount_AndRetriesUseUniqueVendorTxCode()
    {
        var invoiceId = Guid.NewGuid();
        var otherInvoiceId = Guid.NewGuid();
        var capturedVendorTxCodes = new List<string>();
        var challengeMode = "mismatch_invoice";

        var httpFactory = CreateMockHttpClientFactory((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/3d-secure-challenge", StringComparison.OrdinalIgnoreCase))
            {
                return challengeMode switch
                {
                    "mismatch_invoice" => JsonResponse(new
                    {
                        transactionId = "opayo_3ds_sec_1",
                        transactionType = "Payment",
                        vendorTxCode = $"{otherInvoiceId:N}-1111111",
                        status = "Ok",
                        currency = "GBP",
                        amount = new { totalAmount = 2500 }
                    }),
                    "mismatch_currency" => JsonResponse(new
                    {
                        transactionId = "opayo_3ds_sec_1",
                        transactionType = "Payment",
                        vendorTxCode = $"{invoiceId:N}-1111111",
                        status = "Ok",
                        currency = "EUR",
                        amount = new { totalAmount = 2500 }
                    }),
                    "missing_amount" => JsonResponse(new
                    {
                        transactionId = "opayo_3ds_sec_1",
                        transactionType = "Payment",
                        vendorTxCode = $"{invoiceId:N}-1111111",
                        status = "Ok",
                        currency = "GBP"
                    }),
                    _ => JsonResponse(new
                    {
                        transactionId = "opayo_3ds_sec_1",
                        transactionType = "Payment",
                        vendorTxCode = $"{invoiceId:N}-1111111",
                        status = "Ok",
                        currency = "GBP",
                        amount = new { totalAmount = 2500 }
                    })
                };
            }

            if (body != null)
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("vendorTxCode", out var vtc))
                {
                    capturedVendorTxCodes.Add(vtc.GetString() ?? string.Empty);
                }
            }

            return JsonResponse(new
            {
                transactionId = $"opayo_try_{capturedVendorTxCodes.Count}",
                transactionType = "Payment",
                status = "Ok",
                currency = "GBP",
                amount = new { totalAmount = 2500 }
            });
        });

        using var provider = new OpayoPaymentProvider(NullLogger<OpayoPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "testvendor",
            ["integrationKey"] = "key1",
            ["integrationPassword"] = "pass1"
        }));

        // Two payment attempts for the same invoice produce unique <=40 char vendorTxCodes prefixed by InvoiceId:N
        for (var i = 0; i < 2; i++)
        {
            var res = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
            {
                InvoiceId = invoiceId,
                ProviderAlias = "opayo",
                SessionId = "MSK-1",
                PaymentMethodToken = $"card_{i}",
                Amount = 25m,
                CurrencyCode = "GBP"
            });
            res.Success.ShouldBeTrue();
        }

        capturedVendorTxCodes.Count.ShouldBe(2);
        capturedVendorTxCodes[0].ShouldStartWith($"{invoiceId:N}-");
        capturedVendorTxCodes[1].ShouldStartWith($"{invoiceId:N}-");
        capturedVendorTxCodes[0].Length.ShouldBeLessThanOrEqualTo(40);
        capturedVendorTxCodes[0].ShouldNotBe(capturedVendorTxCodes[1]);

        // 3DS challenge rejects mismatched invoice vendorTxCode
        challengeMode = "mismatch_invoice";
        var wrongInv = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "opayo",
            CurrencyCode = "GBP",
            FormData = new Dictionary<string, string> { ["cRes"] = "cres_1", ["transactionId"] = "opayo_3ds_sec_1" }
        });
        wrongInv.Success.ShouldBeFalse();

        // 3DS challenge rejects mismatched currency
        challengeMode = "mismatch_currency";
        var wrongCurr = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "opayo",
            CurrencyCode = "GBP",
            FormData = new Dictionary<string, string> { ["cRes"] = "cres_1", ["transactionId"] = "opayo_3ds_sec_1" }
        });
        wrongCurr.Success.ShouldBeFalse();

        // 3DS challenge rejects missing gateway amount (fail-closed)
        challengeMode = "missing_amount";
        var missingAmt = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "opayo",
            Amount = 25m,
            CurrencyCode = "GBP",
            FormData = new Dictionary<string, string> { ["cRes"] = "cres_1", ["transactionId"] = "opayo_3ds_sec_1" }
        });
        missingAmt.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task Buckaroo_ManualCreditCardOmitsConflictingServices_AndCaptureCancelPushPopulatesOriginalTransactionId()
    {
        var invoiceId = Guid.NewGuid();
        string? capturedCreditCardBody = null;
        var httpFactory = CreateMockHttpClientFactory((_, body) =>
        {
            capturedCreditCardBody = body;
            return JsonResponse(new
            {
                Key = "BRQ-CC-1",
                Status = new { Code = new { Code = 190 } },
                RequiredAction = new { RedirectURL = "https://testcheckout.buckaroo.nl/html/redirect/cc" }
            });
        });

        using var provider = new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "WEBKEY123",
            ["secretKey"] = "SUPERSECRET",
            ["captureMode"] = "manual"
        }));

        var session = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "creditcard",
            Amount = 50.00m,
            Currency = "EUR",
            ReturnUrl = "https://shop.test/return",
            CancelUrl = "https://shop.test/cancel"
        });
        session.Success.ShouldBeTrue();
        capturedCreditCardBody.ShouldNotBeNull();
        capturedCreditCardBody!.ShouldContain("\"ServicesSelectableByClient\":\"visa,mastercard,amex,maestro\"");
        capturedCreditCardBody.ShouldNotContain("\"Services\":");

        var capturePush = JsonSerializer.Serialize(new
        {
            Transaction = new
            {
                Key = "BRQ-CAP-99",
                OriginalTransactionKey = "BRQ-AUTH-88",
                Invoice = invoiceId.ToString("N"),
                Currency = "EUR",
                AmountDebit = 50.00m,
                Status = new { Code = new { Code = 190 } },
                Services = new[] { new { Name = "visa", Action = "Capture" } }
            }
        });
        var captureRes = await provider.ProcessWebhookAsync(capturePush, new Dictionary<string, string>());
        captureRes.Success.ShouldBeTrue();
        captureRes.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        captureRes.IsAuthorizedOnly.ShouldBeFalse();
        captureRes.TransactionId.ShouldBe("BRQ-CAP-99");
        captureRes.OriginalTransactionId.ShouldBe("BRQ-AUTH-88");

        var cancelAuthPush = JsonSerializer.Serialize(new
        {
            Transaction = new
            {
                Key = "BRQ-VOID-77",
                OriginalTransactionKey = "BRQ-AUTH-88",
                Invoice = invoiceId.ToString("N"),
                Currency = "EUR",
                AmountCredit = 50.00m,
                Status = new { Code = new { Code = 190 } },
                Services = new[] { new { Name = "visa", Action = "CancelAuthorize" } }
            }
        });
        var cancelRes = await provider.ProcessWebhookAsync(cancelAuthPush, new Dictionary<string, string>());
        cancelRes.Success.ShouldBeTrue();
        cancelRes.EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        cancelRes.TransactionId.ShouldBe("BRQ-VOID-77");
        cancelRes.OriginalTransactionId.ShouldBe("BRQ-AUTH-88");
    }

    [Fact]
    public async Task Klarna_ProcessPaymentWithAuthorizationToken_ForwardsOrderLinesAndTaxAmount()
    {
        var invoiceId = Guid.NewGuid();
        string? capturedOrderBody = null;
        var httpFactory = CreateMockHttpClientFactory((_, body) =>
        {
            capturedOrderBody = body;
            return JsonResponse(new { order_id = "klarna_tax_ord_1", fraud_status = "ACCEPTED" });
        });

        using var klarna = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, CreateCurrencyService(), httpFactory);
        await klarna.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "PK999",
            ["password"] = "klarna-pass",
            ["region"] = "EU",
            ["autoCapture"] = "true"
        }));

        var result = await klarna.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "klarna",
            AuthorizationToken = "auth_tok_tax",
            Amount = 119.00m,
            CurrencyCode = "EUR",
            TaxAmount = 19.00m,
            OrderLines =
            [
                new PaymentRequestLineItem
                {
                    Name = "Espresso Machine",
                    Sku = "ESP-1",
                    Quantity = 1,
                    UnitPrice = 119.00m,
                    TotalAmount = 119.00m,
                    TaxAmount = 19.00m,
                    TaxRate = 19m
                }
            ]
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        capturedOrderBody.ShouldNotBeNull();
        capturedOrderBody!.ShouldContain("\"order_tax_amount\":1900");
        capturedOrderBody.ShouldContain("\"tax_rate\":1900");
        capturedOrderBody.ShouldContain("\"total_tax_amount\":1900");
        capturedOrderBody.ShouldContain("\"reference\":\"ESP-1\"");
    }

    private static HttpResponseMessage JsonResponse(object body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return responder(request, body);
        }
    }
}
