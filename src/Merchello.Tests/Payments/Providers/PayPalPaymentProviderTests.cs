using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging;
using Moq;
using PaypalServerSdk.Standard;
using PaypalServerSdk.Standard.Authentication;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class PayPalPaymentProviderTests
{
    private static async Task<PayPalPaymentProvider> CreateConfiguredProviderAsync(
        HttpMessageHandler handler,
        bool isTestMode = true,
        string captureMode = "CAPTURE",
        bool wireSdkClient = false)
    {
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        var loggerMock = new Mock<ILogger<PayPalPaymentProvider>>();
        var provider = new PayPalPaymentProvider(factoryMock.Object, currencyService: null, logger: loggerMock.Object);

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "test_client_id",
            ["clientSecret"] = "test_client_secret",
            ["webhookId"] = "WH-TEST-123",
            ["brandName"] = "Merchello Test Store",
            ["captureMode"] = captureMode
        }, isTestMode: isTestMode));

        if (wireSdkClient)
        {
            var sdkHttpClient = new HttpClient(handler, disposeHandler: false);
            var sdkClient = new PaypalServerSdkClient.Builder()
                .ClientCredentialsAuth(
                    new ClientCredentialsAuthModel.Builder("test_client_id", "test_client_secret").Build())
                .Environment(isTestMode
                    ? PaypalServerSdk.Standard.Environment.Sandbox
                    : PaypalServerSdk.Standard.Environment.Production)
                .HttpClientConfig(cfg => cfg.HttpClientInstance(sdkHttpClient, overrideHttpClientConfiguration: false))
                .Build();
            provider.SetClientForTesting(sdkClient);
        }

        return provider;
    }

    [Fact]
    public void GetAvailablePaymentMethods_UsesPayPalBrandLogoForPayPalAndPayLater()
    {
        var factoryMock = new Mock<IHttpClientFactory>();
        var loggerMock = new Mock<ILogger<PayPalPaymentProvider>>();
        var provider = new PayPalPaymentProvider(factoryMock.Object, currencyService: null, logger: loggerMock.Object);

        provider.Metadata.IconHtml.ShouldBe(ProviderBrandLogoCatalog.PayPal);

        var methods = provider.GetAvailablePaymentMethods();
        methods.Single(m => m.Alias == "paypal").IconHtml.ShouldBe(ProviderBrandLogoCatalog.PayPal);
        methods.Single(m => m.Alias == "paylater").IconHtml.ShouldBe(ProviderBrandLogoCatalog.PayPal);
    }

    [Fact]
    public async Task ConfigureAsync_WithNullConfiguration_ClearsStaleClientAndOAuthCache()
    {
        var oauthCalls = 0;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                oauthCalls++;
                return JsonResponse(HttpStatusCode.OK, $$"""{"access_token":"tok_{{oauthCalls}}","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Delete)
            {
                return JsonResponse(HttpStatusCode.NoContent, "");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);
        (await provider.DeleteVaultedMethodAsync("tok_1")).ShouldBeTrue();
        oauthCalls.ShouldBe(1);

        // Clearing configuration must clear both _client and cached OAuth token
        await provider.ConfigureAsync(null);

        var webhookResult = await provider.ProcessWebhookAsync("{}", new Dictionary<string, string>());
        webhookResult.Success.ShouldBeFalse();
        webhookResult.ErrorMessage!.ShouldContain("configured");

        // Reconfiguring must fetch a fresh OAuth token rather than reusing cleared cache
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "test_client_id",
            ["clientSecret"] = "test_client_secret",
            ["webhookId"] = "WH-TEST-123"
        }, isTestMode: true));

        (await provider.DeleteVaultedMethodAsync("tok_2")).ShouldBeTrue();
        oauthCalls.ShouldBe(2);
    }

    [Fact]
    public async Task OAuthTokenCache_ReusesTokenWithinInstance_RetriesOnceOn401_AndIsolatesInstances()
    {
        var oauthCalls = 0;
        var deleteAttempts = 0;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                oauthCalls++;
                return JsonResponse(HttpStatusCode.OK, $$"""{"access_token":"tok_{{oauthCalls}}","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Delete)
            {
                deleteAttempts++;
                // Simulate expired token on 3rd call (401 -> refresh -> retry succeeds)
                if (deleteAttempts == 3 && req.Headers.Authorization?.Parameter == "tok_1")
                {
                    return JsonResponse(HttpStatusCode.Unauthorized, """{"error":"invalid_token"}""");
                }

                return JsonResponse(HttpStatusCode.NoContent, "");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var providerA = await CreateConfiguredProviderAsync(handler);
        var providerB = await CreateConfiguredProviderAsync(handler);

        // Two sequential calls on providerA share one cached OAuth token
        (await providerA.DeleteVaultedMethodAsync("m1")).ShouldBeTrue();
        (await providerA.DeleteVaultedMethodAsync("m2")).ShouldBeTrue();
        oauthCalls.ShouldBe(1);

        // Third call receives 401 -> refreshes token and retries once
        (await providerA.DeleteVaultedMethodAsync("m3")).ShouldBeTrue();
        oauthCalls.ShouldBe(2);

        // Separate provider instance (different store) must NOT share providerA's cached token
        (await providerB.DeleteVaultedMethodAsync("m4")).ShouldBeTrue();
        oauthCalls.ShouldBe(3);
    }

    [Fact]
    public async Task ProcessWebhookAsync_PaymentSaleCompleted_ExtractsLegacyTotalAndCurrency()
    {
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);

        var payload = """
            {
                "id": "WH-SALE-1",
                "event_type": "PAYMENT.SALE.COMPLETED",
                "resource": {
                    "id": "SALE-999",
                    "billing_agreement_id": "I-SUB123456",
                    "amount": {
                        "total": "29.99",
                        "currency": "GBP"
                    }
                }
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.SubscriptionRenewed);
        result.TransactionId.ShouldBe("SALE-999");
        result.Amount.ShouldBe(29.99m);
        result.CurrencyCode.ShouldBe("GBP");
        result.SubscriptionData.ShouldNotBeNull();
        result.SubscriptionData!.ProviderSubscriptionId.ShouldBe("I-SUB123456");
        result.SubscriptionData.Amount.ShouldBe(29.99m);
        result.SubscriptionData.CurrencyCode.ShouldBe("GBP");
    }

    [Fact]
    public async Task ProcessWebhookAsync_InvoicingInvoicePaidAndCancelled_MapsCorrectly()
    {
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);
        var invoiceId = Guid.NewGuid();

        var paidPayload = $$"""
            {
                "id": "WH-INV-PAID",
                "event_type": "INVOICING.INVOICE.PAID",
                "resource": {
                    "invoice": {
                        "id": "INV2-ABC-123",
                        "status": "PAID",
                        "detail": {
                            "reference": "{{invoiceId}}",
                            "currency_code": "EUR"
                        },
                        "amount": { "currency_code": "EUR", "value": "120.00" },
                        "payments": {
                            "paid_amount": { "currency_code": "EUR", "value": "120.00" },
                            "transactions": [
                                { "payment_id": "PAYID-LINK-77", "amount": { "currency_code": "EUR", "value": "120.00" } }
                            ]
                        }
                    }
                }
            }
            """;

        var paidResult = await provider.ProcessWebhookAsync(paidPayload, new Dictionary<string, string>());
        paidResult.Success.ShouldBeTrue();
        paidResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        paidResult.InvoiceId.ShouldBe(invoiceId);
        paidResult.TransactionId.ShouldBe("PAYID-LINK-77");
        paidResult.Amount.ShouldBe(120.00m);
        paidResult.CurrencyCode.ShouldBe("EUR");

        var cancelPayload = $$"""
            {
                "id": "WH-INV-CANCEL",
                "event_type": "INVOICING.INVOICE.CANCELLED",
                "resource": {
                    "invoice": {
                        "id": "INV2-ABC-123",
                        "status": "CANCELLED",
                        "detail": {
                            "reference": "{{invoiceId}}",
                            "currency_code": "EUR"
                        }
                    }
                }
            }
            """;

        var cancelResult = await provider.ProcessWebhookAsync(cancelPayload, new Dictionary<string, string>());
        cancelResult.Success.ShouldBeTrue();
        cancelResult.EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        cancelResult.InvoiceId.ShouldBe(invoiceId);
        cancelResult.TransactionId.ShouldBe("INV2-ABC-123");
    }

    [Fact]
    public async Task ProcessWebhookAsync_DisputeCreatedAndResolved_HandlesInlineAndFetchedDisputeDetails()
    {
        var fetchedDisputeCalled = false;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_disp","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/v1/customer/disputes/PP-D-FETCH1", StringComparison.Ordinal))
            {
                fetchedDisputeCalled = true;
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "dispute_id": "PP-D-FETCH1",
                        "reason": "UNAUTHORIZED",
                        "dispute_amount": { "currency_code": "USD", "value": "88.50" },
                        "disputed_transactions": [
                            { "seller_transaction_id": "CAP-ORIG-88" }
                        ]
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        // Dispute created without disputed_transactions -> fetches /v1/customer/disputes/{id}
        var createdPayload = """
            {
                "id": "WH-DISP-1",
                "event_type": "CUSTOMER.DISPUTE.CREATED",
                "resource": {
                    "dispute_id": "PP-D-FETCH1",
                    "reason": "UNAUTHORIZED"
                }
            }
            """;

        var createdResult = await provider.ProcessWebhookAsync(createdPayload, new Dictionary<string, string>());
        fetchedDisputeCalled.ShouldBeTrue();
        createdResult.Success.ShouldBeTrue();
        createdResult.EventType.ShouldBe(WebhookEventType.DisputeOpened);
        createdResult.TransactionId.ShouldBe("PP-D-FETCH1");
        createdResult.OriginalTransactionId.ShouldBe("CAP-ORIG-88");
        createdResult.Amount.ShouldBe(88.50m);
        createdResult.CurrencyCode.ShouldBe("USD");

        // Dispute resolved in seller's favour -> won
        var wonPayload = """
            {
                "id": "WH-DISP-2",
                "event_type": "CUSTOMER.DISPUTE.RESOLVED",
                "resource": {
                    "dispute_id": "PP-D-WON",
                    "reason": "ITEM_NOT_RECEIVED",
                    "dispute_amount": { "currency_code": "USD", "value": "50.00" },
                    "disputed_transactions": [{ "seller_transaction_id": "CAP-WON-1" }],
                    "dispute_outcome": { "outcome_code": "RESOLVED_SELLER_FAVOUR" }
                }
            }
            """;

        var wonResult = await provider.ProcessWebhookAsync(wonPayload, new Dictionary<string, string>());
        wonResult.Success.ShouldBeTrue();
        wonResult.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        wonResult.DisputeOutcome.ShouldBe("won");
        wonResult.OriginalTransactionId.ShouldBe("CAP-WON-1");

        // Dispute resolved in buyer's favour -> lost
        var lostPayload = """
            {
                "id": "WH-DISP-3",
                "event_type": "CUSTOMER.DISPUTE.RESOLVED",
                "resource": {
                    "dispute_id": "PP-D-LOST",
                    "dispute_amount": { "currency_code": "USD", "value": "50.00" },
                    "disputed_transactions": [{ "seller_transaction_id": "CAP-LOST-1" }],
                    "dispute_outcome": { "outcome_code": "RESOLVED_BUYER_FAVOUR" }
                }
            }
            """;

        var lostResult = await provider.ProcessWebhookAsync(lostPayload, new Dictionary<string, string>());
        lostResult.Success.ShouldBeTrue();
        lostResult.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        lostResult.DisputeOutcome.ShouldBe("lost");
    }

    [Fact]
    public async Task ProcessWebhookAsync_CaptureReversed_CaptureCompletedSettlement_AndAuthorizationEvents()
    {
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);
        var invoiceId = Guid.NewGuid();

        var reversedPayload = $$"""
            {
                "id": "WH-REV-1",
                "event_type": "PAYMENT.CAPTURE.REVERSED",
                "resource": {
                    "id": "CAP-55",
                    "custom_id": "{{invoiceId}}",
                    "amount": { "currency_code": "USD", "value": "40.00" },
                    "status_details": { "reason": "CHARGEBACK" }
                }
            }
            """;

        var reversedResult = await provider.ProcessWebhookAsync(reversedPayload, new Dictionary<string, string>());
        reversedResult.Success.ShouldBeTrue();
        reversedResult.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        reversedResult.OriginalTransactionId.ShouldBe("CAP-55");
        reversedResult.Amount.ShouldBe(40.00m);
        reversedResult.Reason.ShouldBe("CHARGEBACK");

        var completedPayload = $$"""
            {
                "id": "WH-CAP-1",
                "event_type": "PAYMENT.CAPTURE.COMPLETED",
                "resource": {
                    "id": "CAP-56",
                    "custom_id": "{{invoiceId}}",
                    "amount": { "currency_code": "EUR", "value": "100.00" },
                    "seller_receivable_breakdown": {
                        "receivable_amount": { "currency_code": "USD", "value": "108.50" },
                        "exchange_rate": { "value": "1.085" }
                    }
                }
            }
            """;

        var completedResult = await provider.ProcessWebhookAsync(completedPayload, new Dictionary<string, string>());
        completedResult.Success.ShouldBeTrue();
        completedResult.SettlementCurrency.ShouldBe("USD");
        completedResult.SettlementAmount.ShouldBe(108.50m);
        completedResult.SettlementExchangeRate.ShouldBe(1.085m);

        var authCreatedPayload = $$"""
            {
                "id": "WH-AUTH-1",
                "event_type": "PAYMENT.AUTHORIZATION.CREATED",
                "resource": {
                    "id": "AUTH-77",
                    "custom_id": "{{invoiceId}}",
                    "amount": { "currency_code": "USD", "value": "60.00" }
                }
            }
            """;

        var authResult = await provider.ProcessWebhookAsync(authCreatedPayload, new Dictionary<string, string>());
        authResult.Success.ShouldBeTrue();
        authResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        authResult.IsAuthorizedOnly.ShouldBeTrue();
        authResult.TransactionId.ShouldBe("AUTH-77");
    }

    [Fact]
    public async Task ValidateWebhookAsync_AcceptsLeadingBomAndWhitespace()
    {
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_wh","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/v1/notifications/verify-webhook-signature", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"verification_status":"SUCCESS"}""");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);
        var headers = new Dictionary<string, string>
        {
            ["PAYPAL-TRANSMISSION-ID"] = "tx-id",
            ["PAYPAL-TRANSMISSION-TIME"] = DateTimeOffset.UtcNow.ToString("O"),
            ["PAYPAL-CERT-URL"] = "https://api.sandbox.paypal.com/cert",
            ["PAYPAL-AUTH-ALGO"] = "SHA256withRSA",
            ["PAYPAL-TRANSMISSION-SIG"] = "sig-value"
        };

        var valid = await provider.ValidateWebhookAsync("\uFEFF   {\"id\":\"WH-1\"}", headers);
        valid.ShouldBeTrue();
    }

    [Fact]
    public async Task CreatePaymentLinkAsync_SendsPreferHeader_ReconcilesLineItems_AndExtractsHostedUrl()
    {
        string? capturedPrefer = null;
        string? capturedInvoiceBody = null;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_link","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v2/invoicing/invoices")
            {
                capturedPrefer = req.Headers.TryGetValues("Prefer", out var vals) ? vals.FirstOrDefault() : null;
                capturedInvoiceBody = body;
                // Minimal link response (verifies fallback parsing of invoice ID from href)
                return JsonResponse(HttpStatusCode.Created, """
                    {
                        "href": "https://api-m.sandbox.paypal.com/v2/invoicing/invoices/INV2-HREF-999",
                        "rel": "self",
                        "method": "GET"
                    }
                    """);
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v2/invoicing/invoices/INV2-HREF-999/send")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "href": "https://www.sandbox.paypal.com/invoice/p/#INV2-HREF-999",
                        "rel": "payer-view",
                        "method": "GET"
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        // Line items sum (50.00) != request.Amount (45.00 due to discount) -> must reconcile to single total item
        var result = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 45.00m,
            Currency = "USD",
            Description = "Order #1001",
            LineItems =
            [
                new PaymentLinkLineItem { Name = "Widget", Amount = 50.00m, Quantity = 1 }
            ]
        });

        result.Success.ShouldBeTrue();
        result.ProviderLinkId.ShouldBe("INV2-HREF-999");
        result.PaymentUrl.ShouldBe("https://www.sandbox.paypal.com/invoice/p/#INV2-HREF-999");
        capturedPrefer.ShouldBe("return=representation");

        using var bodyDoc = JsonDocument.Parse(capturedInvoiceBody!);
        var items = bodyDoc.RootElement.GetProperty("items");
        items.GetArrayLength().ShouldBe(1);
        items[0].GetProperty("unit_amount").GetProperty("value").GetString().ShouldBe("45.00");
    }

    [Fact]
    public async Task DeactivatePaymentLinkAsync_DeletesDraftInvoice_AndTreatsAlreadyCancelledAsTrue()
    {
        var deletedDraft = false;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_deact","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath == "/v2/invoicing/invoices/INV2-DRAFT/cancel")
            {
                return JsonResponse(HttpStatusCode.UnprocessableEntity, """{"name":"UNPROCESSABLE_ENTITY"}""");
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/invoicing/invoices/INV2-DRAFT")
            {
                return JsonResponse(HttpStatusCode.OK, """{"id":"INV2-DRAFT","status":"DRAFT"}""");
            }

            if (req.Method == HttpMethod.Delete && req.RequestUri.AbsolutePath == "/v2/invoicing/invoices/INV2-DRAFT")
            {
                deletedDraft = true;
                return JsonResponse(HttpStatusCode.NoContent, "");
            }

            if (req.RequestUri.AbsolutePath == "/v2/invoicing/invoices/INV2-ALREADY/cancel")
            {
                return JsonResponse(HttpStatusCode.UnprocessableEntity, """{"name":"INVOICE_ALREADY_CANCELLED"}""");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        (await provider.DeactivatePaymentLinkAsync("INV2-DRAFT")).ShouldBeTrue();
        deletedDraft.ShouldBeTrue();

        (await provider.DeactivatePaymentLinkAsync("INV2-ALREADY")).ShouldBeTrue();
    }

    [Fact]
    public async Task VoidPaymentAsync_VoidsAuthorizationViaSdk()
    {
        var voidCalled = false;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Post &&
                req.RequestUri.AbsolutePath.EndsWith("/v2/payments/authorizations/AUTH-123/void", StringComparison.Ordinal))
            {
                voidCalled = true;
                return JsonResponse(HttpStatusCode.OK, """{"id":"AUTH-123","status":"VOIDED"}""");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.VoidPaymentAsync("AUTH-123");

        voidCalled.ShouldBeTrue();
        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("AUTH-123");
    }

    [Fact]
    public async Task CapturePaymentAsync_SetsFinalCaptureTrue_ReplacePaymentTransactionId_AndFailsOnDeclined()
    {
        string? capturedCaptureBody = null;
        var captureStatusToReturn = "COMPLETED";

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Post &&
                req.RequestUri.AbsolutePath.EndsWith("/v2/payments/authorizations/AUTH-500/capture", StringComparison.Ordinal))
            {
                capturedCaptureBody = body;
                return JsonResponse(HttpStatusCode.Created, $$"""
                    {
                        "id": "CAP-500",
                        "status": "{{captureStatusToReturn}}",
                        "amount": { "currency_code": "GBP", "value": "35.00" }
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        // Partial capture with explicit currency -> FinalCapture must be true & ReplacePaymentTransactionId must be true
        var successResult = await provider.CapturePaymentAsync("AUTH-500", amount: 35.00m, currencyCode: "GBP");
        successResult.Success.ShouldBeTrue();
        successResult.TransactionId.ShouldBe("CAP-500");
        successResult.AmountCaptured.ShouldBe(35.00m);
        successResult.ReplacePaymentTransactionId.ShouldBeTrue();

        capturedCaptureBody.ShouldNotBeNullOrWhiteSpace();
        using (var doc = JsonDocument.Parse(capturedCaptureBody!))
        {
            doc.RootElement.GetProperty("final_capture").GetBoolean().ShouldBeTrue();
            doc.RootElement.GetProperty("amount").GetProperty("currency_code").GetString().ShouldBe("GBP");
        }

        // Declined capture must return Failure
        captureStatusToReturn = "DECLINED";
        var declinedResult = await provider.CapturePaymentAsync("AUTH-500", amount: 35.00m, currencyCode: "GBP");
        declinedResult.Success.ShouldBeFalse();
        declinedResult.ErrorMessage!.ShouldContain("Declined");
    }

    [Fact]
    public async Task CapturePaymentAsync_FailsClosedWhenCurrencyMissingOnAuthorization()
    {
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Get &&
                req.RequestUri.AbsolutePath.EndsWith("/v2/payments/authorizations/AUTH-NOCURR", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"id":"AUTH-NOCURR","status":"CREATED"}""");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.CapturePaymentAsync("AUTH-NOCURR", amount: 25.00m);

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("currency");
    }

    [Fact]
    public async Task BuildPayPalJsSdkUrl_AlwaysIncludesPayLaterFunding()
    {
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);

        var paypalUrl = provider.BuildPayPalJsSdkUrl("USD", "paypal");
        var payLaterUrl = provider.BuildPayPalJsSdkUrl("USD", "paylater");

        paypalUrl.ShouldContain("enable-funding=paylater");
        payLaterUrl.ShouldContain("enable-funding=paylater");
        paypalUrl.ShouldBe(payLaterUrl);
    }

    [Fact]
    public async Task ValidatePayPalCapturedAmountAndCurrency_FailsClosedWhenActualCurrencyMissing()
    {
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);

        var error = provider.ValidatePayPalCapturedAmountAndCurrency(
            actualAmount: 100m,
            actualCurrency: null,
            expectedAmount: 100m,
            expectedCurrency: "GBP");

        error.ShouldNotBeNullOrWhiteSpace();
        error!.ShouldContain("currency is missing");
    }

    [Fact]
    public async Task PatchExpressOrderAsync_PatchesAmountAndShippingOptionsViaSdk()
    {
        string? capturedPatchBody = null;
        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Patch &&
                req.RequestUri.AbsolutePath.EndsWith("/v2/checkout/orders/ORD-EXP-1", StringComparison.Ordinal))
            {
                capturedPatchBody = body;
                return JsonResponse(HttpStatusCode.NoContent, "");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var (success, error) = await provider.PatchExpressOrderAsync(
            orderId: "ORD-EXP-1",
            total: 54.00m,
            currency: "USD",
            shippingAmount: 10.00m,
            taxAmount: 4.00m,
            shippingOptions:
            [
                new ExpressQuoteShippingOptionDto
                {
                    GroupId = Guid.NewGuid(),
                    SelectionKey = "so:std",
                    Name = "Standard Shipping",
                    Amount = 10.00m,
                    IsSelected = true
                }
            ]);

        success.ShouldBeTrue();
        error.ShouldBeNull();
        capturedPatchBody.ShouldNotBeNullOrWhiteSpace();
        capturedPatchBody!.ShouldContain("/purchase_units/@reference_id=='default'/amount");
        capturedPatchBody.ShouldContain("/purchase_units/@reference_id=='default'/shipping/options");
    }

    [Fact]
    public async Task CreateAndGetSubscriptionAsync_SupportsTrialDays_RejectsMissingId_AndFetchesRemoteStatus()
    {
        string? capturedCreateBody = null;
        string? capturedRequestId = null;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sub","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v1/billing/subscriptions")
            {
                capturedCreateBody = body;
                capturedRequestId = req.Headers.TryGetValues("PayPal-Request-Id", out var vals)
                    ? vals.FirstOrDefault()
                    : null;
                return JsonResponse(HttpStatusCode.Created, """{"status":"APPROVAL_PENDING"}"""); // Intentionally missing id
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v1/billing/subscriptions/I-REMOTE-1")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "id": "I-REMOTE-1",
                        "plan_id": "P-PLAN-1",
                        "status": "SUSPENDED",
                        "billing_info": {
                            "next_billing_time": "2026-06-01T00:00:00Z"
                        }
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        // Missing id must fail explicitly rather than fabricating I-...; localhost fallback must NOT be sent
        var createResult = await provider.CreateSubscriptionAsync(new CreateProviderSubscriptionRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "buyer@example.com",
            ProductId = Guid.NewGuid(),
            PlanName = "Pro Monthly",
            ProviderPlanId = "P-PLAN-1",
            UnitAmount = 19.99m,
            CurrencyCode = "USD",
            TrialDays = 7
        });

        createResult.Success.ShouldBeFalse();
        capturedRequestId.ShouldNotBeNullOrWhiteSpace();
        capturedCreateBody.ShouldNotBeNullOrWhiteSpace();
        capturedCreateBody!.ShouldNotContain("localhost");
        capturedCreateBody.ShouldContain("start_time");

        // GetProviderSubscriptionAsync fetches and maps remote status
        var remote = await provider.GetProviderSubscriptionAsync("I-REMOTE-1");
        remote.Success.ShouldBeTrue();
        remote.ProviderSubscriptionId.ShouldBe("I-REMOTE-1");
        remote.ProviderPlanId.ShouldBe("P-PLAN-1");
        remote.Status.ShouldBe(Merchello.Core.Subscriptions.Models.SubscriptionStatus.Paused);
    }

    [Fact]
    public async Task ProcessWebhookAsync_CaptureCompletedExtractsUpAuthId_AndCaptureReversedPreservesCaptureId()
    {
        var invoiceId = Guid.NewGuid();
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var captureCompletedPayload = $$"""
            {
              "id": "WH-CAP-1",
              "event_type": "PAYMENT.CAPTURE.COMPLETED",
              "resource": {
                "id": "CAP-9001",
                "custom_id": "{{invoiceId}}",
                "amount": { "currency_code": "USD", "value": "50.00" },
                "links": [
                  { "href": "https://api-m.sandbox.paypal.com/v2/payments/captures/CAP-9001", "rel": "self" },
                  { "href": "https://api-m.sandbox.paypal.com/v2/payments/authorizations/AUTH-8001", "rel": "up" }
                ]
              }
            }
            """;

        var capResult = await provider.ProcessWebhookAsync(captureCompletedPayload, new Dictionary<string, string>());
        capResult.Success.ShouldBeTrue();
        capResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        capResult.TransactionId.ShouldBe("CAP-9001");
        capResult.OriginalTransactionId.ShouldBe("AUTH-8001");

        var captureReversedPayload = $$"""
            {
              "id": "WH-REV-1",
              "event_type": "PAYMENT.CAPTURE.REVERSED",
              "resource": {
                "id": "CAP-9001",
                "custom_id": "{{invoiceId}}",
                "amount": { "currency_code": "USD", "value": "50.00" },
                "links": [
                  { "href": "https://api-m.sandbox.paypal.com/v2/checkout/orders/ORD-7001", "rel": "up" }
                ]
              }
            }
            """;

        var revResult = await provider.ProcessWebhookAsync(captureReversedPayload, new Dictionary<string, string>());
        revResult.Success.ShouldBeTrue();
        revResult.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        revResult.OriginalTransactionId.ShouldBe("CAP-9001");
        revResult.TransactionId.ShouldBe("WH-REV-1");

        // Dispose should be safe and idempotent (LOW-24)
        provider.Dispose();
        provider.Dispose();
    }

    [Fact]
    public async Task PatchExpressOrderAsync_RetriesReplaceBeforeAmountOnly_OmitsMultiWarehouseOptions_AndIncludesDiscountBreakdown()
    {
        var patchBodies = new List<string>();
        var firstPatchFailsWith422 = true;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_patch","token_type":"Bearer","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Patch)
            {
                patchBodies.Add(body ?? string.Empty);
                if (firstPatchFailsWith422 && patchBodies.Count == 1)
                {
                    return JsonResponse(HttpStatusCode.UnprocessableEntity, """{"name":"UNPROCESSABLE_ENTITY","message":"Cannot add existing shipping options"}""");
                }

                return JsonResponse(HttpStatusCode.NoContent, "");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        // 1. Single-warehouse with discount/gift-card breakdown: first Add fails -> retries with Replace on shipping/options (NOT amount-only!)
        var group1 = Guid.NewGuid();
        var (ok1, err1) = await provider.PatchExpressOrderAsync(
            orderId: "ORD-PATCH-1",
            total: 25.00m,
            currency: "USD",
            shippingAmount: 10.00m,
            taxAmount: 5.00m,
            shippingOptions:
            [
                new ExpressQuoteShippingOptionDto
                {
                    GroupId = group1,
                    SelectionKey = "so:std",
                    Name = "Standard",
                    Amount = 10.00m,
                    IsSelected = true
                }
            ],
            discountAmount: 40.00m);

        ok1.ShouldBeTrue();
        err1.ShouldBeNull();
        patchBodies.Count.ShouldBe(2);

        using (var firstDoc = JsonDocument.Parse(patchBodies[0]))
        {
            var ops = firstDoc.RootElement.EnumerateArray().ToList();
            ops.Any(p => string.Equals(p.GetProperty("op").GetString(), "add", StringComparison.OrdinalIgnoreCase) &&
                         p.GetProperty("path").GetString() == "/purchase_units/@reference_id=='default'/shipping/options")
                .ShouldBeTrue();
        }

        using (var secondDoc = JsonDocument.Parse(patchBodies[1]))
        {
            var ops = secondDoc.RootElement.EnumerateArray().ToList();
            ops.Any(p => string.Equals(p.GetProperty("op").GetString(), "replace", StringComparison.OrdinalIgnoreCase) &&
                         p.GetProperty("path").GetString() == "/purchase_units/@reference_id=='default'/shipping/options")
                .ShouldBeTrue();

            var amountOp = ops.Single(p => p.GetProperty("path").GetString() == "/purchase_units/@reference_id=='default'/amount");
            var breakdown = amountOp.GetProperty("value").GetProperty("breakdown");
            // Verify breakdown math: item_total(50) + shipping(10) + tax_total(5) - discount(40) == total(25)
            breakdown.GetProperty("item_total").GetProperty("value").GetString().ShouldBe("50.00");
            breakdown.GetProperty("shipping").GetProperty("value").GetString().ShouldBe("10.00");
            breakdown.GetProperty("tax_total").GetProperty("value").GetString().ShouldBe("5.00");
            breakdown.GetProperty("discount").GetProperty("value").GetString().ShouldBe("40.00");
        }

        // 2. Multi-warehouse quotes must omit /shipping/options completely
        patchBodies.Clear();
        firstPatchFailsWith422 = false;
        var group2 = Guid.NewGuid();
        var (ok2, _) = await provider.PatchExpressOrderAsync(
            orderId: "ORD-PATCH-2",
            total: 65.00m,
            currency: "USD",
            shippingAmount: 15.00m,
            taxAmount: 5.00m,
            shippingOptions:
            [
                new ExpressQuoteShippingOptionDto { GroupId = group1, SelectionKey = "so:w1", Name = "WH1", Amount = 7.00m, IsSelected = true },
                new ExpressQuoteShippingOptionDto { GroupId = group2, SelectionKey = "so:w2", Name = "WH2", Amount = 8.00m, IsSelected = true }
            ]);

        ok2.ShouldBeTrue();
        patchBodies.Count.ShouldBe(1);
        patchBodies[0].ShouldNotContain("/shipping/options");
    }

    [Fact]
    public async Task GetAvailablePaymentMethods_OnlyPayPalSupportsSubscriptions()
    {
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.NotFound, "{}"));
        var methods = (await CreateConfiguredProviderAsync(handler)).GetAvailablePaymentMethods();

        methods.Single(m => m.Alias == "paypal").SupportsSubscriptions.ShouldBeTrue();
        methods.Single(m => m.Alias == "paylater").SupportsSubscriptions.ShouldBeFalse();
    }

    [Theory]
    [InlineData("connection-lost", true)]
    [InlineData("timeout", true)]
    [InlineData("unparseable", true)]
    [InlineData("408", true)]
    [InlineData("500", true)]
    [InlineData("503", true)]
    [InlineData("401", false)]
    [InlineData("403", false)]
    [InlineData("422", false)]
    [InlineData("429", false)]
    public async Task CaptureFailure_IsOnlyTransientWhenTheShopperMayHaveBeenCharged(string failure, bool isTransient)
    {
        var invoiceId = Guid.NewGuid();
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", invoiceId.ToString()),
            () => CreateFailure(failure));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));
        result.Success.ShouldBeFalse();
        result.Status.ShouldBe(PaymentResultStatus.Failed);
        result.IsTransientFailure.ShouldBe(isTransient);

        var expressResult = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));
        expressResult.Success.ShouldBeFalse();
        expressResult.Status.ShouldBe(PaymentResultStatus.Failed);
        expressResult.IsTransientFailure.ShouldBe(isTransient);
    }

    [Theory]
    [InlineData("DECLINED", false)]
    [InlineData("FAILED", false)]
    [InlineData("SOME_NEW_STATUS", true)]
    public async Task CaptureStatus_IsOnlyTransientWhenUnrecognised(string captureStatus, bool isTransient)
    {
        var invoiceId = Guid.NewGuid();
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", invoiceId.ToString()),
            () => JsonResponse(HttpStatusCode.Created, OrderJson("COMPLETED", invoiceId.ToString(), captureStatus)));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));
        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isTransient);

        var expressResult = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));
        expressResult.Success.ShouldBeFalse();
        expressResult.IsTransientFailure.ShouldBe(isTransient);
    }

    [Fact]
    public async Task OrderLookupFailure_IsNotTransient_BecauseNothingWasCaptured()
    {
        var captureCalls = 0;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Post)
            {
                captureCalls++;
            }

            return JsonResponse(HttpStatusCode.ServiceUnavailable, "{}");
        });
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(Guid.NewGuid()));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
        captureCalls.ShouldBe(0);
    }

    [Fact]
    public async Task RetryAfterLostCaptureResponse_ReturnsTheExistingCaptureInsteadOfADecline()
    {
        var invoiceId = Guid.NewGuid();
        var captureCalls = 0;
        using var handler = CreateOrderHandler(
            OrderJson("COMPLETED", invoiceId.ToString(), "COMPLETED"),
            () =>
            {
                captureCalls++;
                return CreateFailure("422");
            });
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe("CAP-1");
        result.Amount.ShouldBe(50m);

        var expressResult = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));
        expressResult.Status.ShouldBe(PaymentResultStatus.Completed);
        expressResult.TransactionId.ShouldBe("CAP-1");
        captureCalls.ShouldBe(0);
    }

    [Fact]
    public async Task RetryAfterLostAuthorizeResponse_ReturnsTheExistingAuthorization()
    {
        var invoiceId = Guid.NewGuid();
        var orderJson = OrderJson("COMPLETED", invoiceId.ToString(), "CREATED")
            .Replace("\"intent\": \"CAPTURE\"", "\"intent\": \"AUTHORIZE\"")
            .Replace("\"captures\"", "\"authorizations\"");
        using var handler = CreateOrderHandler(orderJson, () => CreateFailure("422"));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));
        result.Status.ShouldBe(PaymentResultStatus.Authorized);
        result.TransactionId.ShouldBe("CAP-1");

        var expressResult = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));
        expressResult.Status.ShouldBe(PaymentResultStatus.Authorized);
        expressResult.TransactionId.ShouldBe("CAP-1");
    }

    [Fact]
    public async Task ProcessExpressCheckoutAsync_RejectsAnOrderAlreadyCapturedForAnotherInvoice()
    {
        using var handler = CreateOrderHandler(
            OrderJson("COMPLETED", Guid.NewGuid().ToString(), "COMPLETED"),
            () => CreateFailure("422"));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(Guid.NewGuid()));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessExpressCheckoutAsync_LinksOrderToInvoiceBeforeCapturing_SoWebhooksCanBeMatched()
    {
        var invoiceId = Guid.NewGuid();
        List<string> calls = [];
        string? patchBody = null;
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", customId: null),
            () =>
            {
                calls.Add("capture");
                return JsonResponse(HttpStatusCode.Created, OrderJson("COMPLETED", invoiceId.ToString(), "PENDING"));
            },
            body =>
            {
                calls.Add("patch");
                patchBody = body;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            });
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));

        result.Status.ShouldBe(PaymentResultStatus.Pending);
        string.Join(",", calls).ShouldBe("patch,capture");
        using var doc = JsonDocument.Parse(patchBody!);
        var patch = doc.RootElement.EnumerateArray().Single();
        patch.GetProperty("path").GetString().ShouldBe("/purchase_units/@reference_id=='default'/custom_id");
        patch.GetProperty("value").GetString().ShouldBe(invoiceId.ToString());
    }

    [Fact]
    public async Task ProcessExpressCheckoutAsync_StillCapturesWhenLinkingTheInvoiceFails()
    {
        var invoiceId = Guid.NewGuid();
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", customId: null),
            () => JsonResponse(HttpStatusCode.Created, OrderJson("COMPLETED", customId: null, "COMPLETED")),
            _ => CreateFailure("422"));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));

        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe("CAP-1");
    }

    [Theory]
    [InlineData("connection-lost", true)]
    [InlineData("timeout", true)]
    [InlineData("unparseable", true)]
    [InlineData("408", true)]
    [InlineData("500", true)]
    [InlineData("403", false)]
    [InlineData("422", false)]
    [InlineData("429", false)]
    public async Task ChargeVaultedMethodAsync_IsOnlyTransientWhenTheShopperMayHaveBeenCharged(string failure, bool isTransient)
    {
        using var handler = new StubHttpMessageHandler((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_vault","expires_in":3600}""")
                : CreateFailure(failure));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ChargeVaultedMethodAsync(CreateVaultedChargeRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isTransient);
    }

    [Theory]
    [InlineData("connection-lost")]
    [InlineData("timeout")]
    [InlineData("503")]
    public async Task ChargeVaultedMethodAsync_IsNotTransientWhenPayPalCouldNotBeReachedToAuthenticate(string failure)
    {
        using var handler = new StubHttpMessageHandler((_, _) => CreateFailure(failure));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ChargeVaultedMethodAsync(CreateVaultedChargeRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessWebhookAsync_RefundFailed_MapsToRefundFailure()
    {
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.NotFound, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessWebhookAsync(
            """
            {
              "id": "WH-REFUND-FAILED",
              "event_type": "PAYMENT.REFUND.FAILED",
              "resource": {
                "id": "REFUND-1",
                "status": "FAILED",
                "amount": { "currency_code": "GBP", "value": "12.50" },
                "links": [
                  { "href": "https://api.paypal.com/v2/payments/refunds/REFUND-1", "rel": "self", "method": "GET" },
                  { "href": "https://api.paypal.com/v2/payments/captures/CAP-1", "rel": "up", "method": "GET" }
                ]
              }
            }
            """,
            new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.RefundFailed);
        result.TransactionId.ShouldBe("REFUND-1");
        result.OriginalTransactionId.ShouldBe("CAP-1");
    }

    [Theory]
    [InlineData("PAYMENT.CAPTURE.DENIED")]
    [InlineData("PAYMENT.CAPTURE.DECLINED")]
    public async Task ProcessWebhookAsync_CaptureDeclined_MapsToPaymentFailed(string eventType)
    {
        var invoiceId = Guid.NewGuid();
        using var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.NotFound, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessWebhookAsync(
            $$"""
            {
              "id": "WH-DECLINED",
              "event_type": "{{eventType}}",
              "resource": { "id": "CAP-1", "status": "DECLINED", "custom_id": "{{invoiceId}}" }
            }
            """,
            new Dictionary<string, string>());

        result.EventType.ShouldBe(WebhookEventType.PaymentFailed);
        result.TransactionId.ShouldBe("CAP-1");
        result.InvoiceId.ShouldBe(invoiceId);
    }

    [Theory]
    [InlineData(-71, true)]
    [InlineData(-74, false)]
    [InlineData(1, false)]
    public async Task ValidateWebhookAsync_AcceptsPayPalsThreeDayRetryPeriod(int hoursFromNow, bool isValid)
    {
        using var handler = new StubHttpMessageHandler((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_wh","expires_in":3600}""")
                : JsonResponse(HttpStatusCode.OK, """{"verification_status":"SUCCESS"}"""));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ValidateWebhookAsync("""{"id":"WH-1"}""", new Dictionary<string, string>
        {
            ["PAYPAL-TRANSMISSION-ID"] = "tx-id",
            ["PAYPAL-TRANSMISSION-TIME"] = DateTimeOffset.UtcNow.AddHours(hoursFromNow).ToString("O"),
            ["PAYPAL-CERT-URL"] = "https://api.sandbox.paypal.com/cert",
            ["PAYPAL-AUTH-ALGO"] = "SHA256withRSA",
            ["PAYPAL-TRANSMISSION-SIG"] = "sig-value"
        });

        result.ShouldBe(isValid);
    }

    private static Dictionary<string, string> CreateSignatureHeaders() => new()
    {
        ["PAYPAL-TRANSMISSION-ID"] = "tx-id",
        ["PAYPAL-TRANSMISSION-TIME"] = DateTimeOffset.UtcNow.ToString("O"),
        ["PAYPAL-CERT-URL"] = "https://api.sandbox.paypal.com/cert?a=1&b=2",
        ["PAYPAL-AUTH-ALGO"] = "SHA256withRSA",
        ["PAYPAL-TRANSMISSION-SIG"] = "sig+value/=="
    };

    private static StubHttpMessageHandler CreateVerifyHandler(Func<string?, HttpResponseMessage> verify) => new((req, body) =>
        req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)
            ? JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_wh","expires_in":3600}""")
            : verify(body));

    /// <summary>PayPal compares the event with what it sent, so an event written anew does not pass.</summary>
    [Fact]
    public async Task ValidateWebhookAsync_ReturnsTheEventToPayPal_CharacterForCharacter()
    {
        const string payload = """
            {"id":"WH-1",  "amount" : 10.00, "price":1.50E+2,
              "summary":"Men's jacket for José & Zoë <b>+1</b> \/ \u00e9 \"new\" 😀", "empty":{ }}
            """;
        string? sent = null;
        using var handler = CreateVerifyHandler(body =>
        {
            sent = body;
            return JsonResponse(HttpStatusCode.OK, """{"verification_status":"SUCCESS"}""");
        });
        var provider = await CreateConfiguredProviderAsync(handler);

        (await provider.ValidateWebhookAsync(payload, CreateSignatureHeaders())).ShouldBeTrue();

        sent.ShouldNotBeNull().ShouldContain(payload);
        using var request = JsonDocument.Parse(sent);
        request.RootElement.GetProperty("webhook_id").GetString().ShouldBe("WH-TEST-123");
        request.RootElement.GetProperty("transmission_id").GetString().ShouldBe("tx-id");
        request.RootElement.GetProperty("transmission_sig").GetString().ShouldBe("sig+value/==");
        request.RootElement.GetProperty("cert_url").GetString().ShouldBe("https://api.sandbox.paypal.com/cert?a=1&b=2");
        request.RootElement.GetProperty("auth_algo").GetString().ShouldBe("SHA256withRSA");
        request.RootElement.TryGetProperty("transmission_time", out _).ShouldBeTrue();
        request.RootElement.GetProperty("webhook_event").GetProperty("id").GetString().ShouldBe("WH-1");
    }

    /// <summary>"Invalid signature" is final for the caller, so it may only be said when PayPal said it.</summary>
    [Theory]
    [InlineData("connection-lost")]
    [InlineData("timeout")]
    [InlineData("500")]
    [InlineData("503")]
    [InlineData("429")]
    [InlineData("401")]
    [InlineData("not-json")]
    [InlineData("no-status")]
    public async Task ValidateWebhookAsync_PayPalGivesNoVerdict_IsNotCalledInvalid(string answer)
    {
        using var handler = CreateVerifyHandler(_ => answer switch
        {
            "connection-lost" => throw new HttpRequestException("connection lost"),
            "timeout" => throw new TaskCanceledException("timeout"),
            "not-json" => JsonResponse(HttpStatusCode.OK, "<html>"),
            "no-status" => JsonResponse(HttpStatusCode.OK, "{}"),
            _ => JsonResponse((HttpStatusCode)int.Parse(answer), "{}")
        });
        var provider = await CreateConfiguredProviderAsync(handler);

        await Should.ThrowAsync<Exception>(() => provider.ValidateWebhookAsync("""{"id":"WH-1"}""", CreateSignatureHeaders()));
    }

    [Theory]
    [InlineData("""{"id":"WH-1"}""", HttpStatusCode.OK, """{"verification_status":"FAILURE"}""")]
    [InlineData("""{"id":"WH-1"}""", HttpStatusCode.BadRequest, """{"name":"VALIDATION_ERROR"}""")]
    [InlineData("""{"id":"WH-1"}""", HttpStatusCode.NotFound, "{}")]
    [InlineData("""{"id":""", HttpStatusCode.OK, """{"verification_status":"SUCCESS"}""")]
    [InlineData("""{"id":"WH-1"},"webhook_event":{"id":"WH-2"}""", HttpStatusCode.OK, """{"verification_status":"SUCCESS"}""")]
    public async Task ValidateWebhookAsync_RefusedByPayPalOrUnreadable_IsInvalid(string payload, HttpStatusCode status, string answer)
    {
        using var handler = CreateVerifyHandler(_ => JsonResponse(status, answer));
        var provider = await CreateConfiguredProviderAsync(handler);

        (await provider.ValidateWebhookAsync(payload, CreateSignatureHeaders())).ShouldBeFalse();
    }

    private static ProcessPaymentRequest CreateProcessRequest(Guid invoiceId) => new()
    {
        InvoiceId = invoiceId,
        ProviderAlias = "paypal",
        MethodAlias = "paypal",
        AuthorizationToken = "ORDER-1",
        Amount = 50m,
        CurrencyCode = "GBP",
        IdempotencyKey = "attempt-1"
    };

    [Theory]
    [InlineData("\"value\": \"49.00\"", "GBP")]
    [InlineData("\"value\": \"50.00\"", "USD")]
    public async Task ProcessExpressCheckoutAsync_CapturedWithAnotherAmountOrCurrency_IsNotCalledFailed(string value, string currency)
    {
        var invoiceId = Guid.NewGuid();
        var captured = OrderJson("COMPLETED", invoiceId.ToString(), "COMPLETED")
            .Replace("\"payments\": { \"captures\": [ { \"id\": \"CAP-1\", \"status\": \"COMPLETED\", \"amount\": { \"currency_code\": \"GBP\", \"value\": \"50.00\" }",
                $"\"payments\": {{ \"captures\": [ {{ \"id\": \"CAP-1\", \"status\": \"COMPLETED\", \"amount\": {{ \"currency_code\": \"{currency}\", {value} }}");
        captured.ShouldContain(value);
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", invoiceId.ToString()),
            () => JsonResponse(HttpStatusCode.Created, captured));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var process = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));
        process.IsTransientFailure.ShouldBeTrue("control: " + process.ErrorMessage);

        var express = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));
        express.Success.ShouldBeFalse();
        express.IsTransientFailure.ShouldBeTrue($"captured, but: {express.Status} '{express.ErrorMessage}'");
        express.TransactionId.ShouldBe("CAP-1");
    }

    [Theory]
    [InlineData("connection-lost")]
    [InlineData("timeout")]
    [InlineData("500")]
    [InlineData("503")]
    [InlineData("429")]
    [InlineData("unparseable")]
    public async Task OneClick_SendsOneCapture(string failure)
    {
        var invoiceId = Guid.NewGuid();
        var captures = 0;
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", invoiceId.ToString()),
            () =>
            {
                captures++;
                return CreateFailure(failure);
            });
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));
        captures.ShouldBe(1);
        await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));
        captures.ShouldBe(2);
    }

    /// <summary>
    /// An earlier request already took the money, and PayPal does not name an invoice. Asking PayPal to capture again
    /// would only bring a refusal, which says nothing about the first payment.
    /// </summary>
    [Fact]
    public async Task ProcessExpressCheckoutAsync_AlreadyCapturedOrderWithoutInvoice_IsUnclearAndNotCapturedAgain()
    {
        var captures = 0;
        using var handler = CreateOrderHandler(
            OrderJson("COMPLETED", customId: null, "COMPLETED"),
            () =>
            {
                captures++;
                return CreateFailure("422");
            });
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(Guid.NewGuid()));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeTrue();
        result.TransactionId.ShouldBe("CAP-1");
        captures.ShouldBe(0);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("another", false)]
    [InlineData("ours-other-amount", true)]
    public async Task ProcessPaymentAsync_AlreadyCapturedOrderThatDoesNotFit_IsOnlyAFailureWhenItNamesAnotherInvoice(string kind, bool isUnclear)
    {
        var invoiceId = Guid.NewGuid();
        var customId = kind switch { "none" => null, "another" => Guid.NewGuid().ToString(), _ => invoiceId.ToString() };
        var order = OrderJson("COMPLETED", customId, "COMPLETED");
        using var handler = CreateOrderHandler(
            kind == "ours-other-amount" ? order.Replace("50.00", "49.00") : order,
            () => CreateFailure("422"));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isUnclear, result.ErrorMessage);
        result.TransactionId.ShouldBe(isUnclear ? "CAP-1" : null);
    }

    /// <summary>
    /// PayPal's answer when the shopper's card or bank refuses. Nothing was charged, and another way to pay in PayPal helps.
    /// </summary>
    [Fact]
    public async Task DeclinedFundingSource_AsksTheShopperToChooseAnotherOne()
    {
        var invoiceId = Guid.NewGuid();
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", invoiceId.ToString()),
            () => CreateRefusal("INSTRUMENT_DECLINED", "The instrument presented  was either declined by the processor or bank, or it can't be used for this payment."));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));
        result.ErrorMessage.ShouldBe("PayPal could not charge the chosen card or account. Please choose another one in PayPal or pay another way.");
        result.IsDefinitive.ShouldBeTrue();
        result.IsTransientFailure.ShouldBeFalse();

        var expressResult = await provider.ProcessExpressCheckoutAsync(CreateExpressRequest(invoiceId));
        expressResult.ErrorMessage.ShouldBe(result.ErrorMessage);
        expressResult.IsDefinitive.ShouldBeTrue();
        expressResult.IsTransientFailure.ShouldBeFalse();
    }

    /// <summary>
    /// PayPal refuses the whole order when its account may not save payment methods. The wish to save must not stop the sale.
    /// </summary>
    [Fact]
    public async Task AccountThatMayNotSave_SellsWithoutSaving_WhenOnlyTheShopperAskedForIt()
    {
        List<(string? RequestId, bool Saves)> orders = [];
        using var handler = CreateSavingRefusedHandler(orders);
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.CreatePaymentSessionAsync(CreateSavingRequest(isSavingOptional: true));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.SessionId.ShouldBe("ORDER-2");
        orders.Select(order => order.Saves).ShouldBe([true, false]);
        orders[1].RequestId.ShouldNotBe(orders[0].RequestId, "PayPal repeats its answer for the same ID");
    }

    [Fact]
    public async Task AccountThatMayNotSave_DoesNotSellASubscription()
    {
        List<(string? RequestId, bool Saves)> orders = [];
        using var handler = CreateSavingRefusedHandler(orders);
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.CreatePaymentSessionAsync(CreateSavingRequest(isSavingOptional: false));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("PayPal cannot save your account in this shop. Please use another payment method.");
        orders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task OrderRefusedForAnotherReason_IsNotSentAgain()
    {
        var calls = 0;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)) return TokenResponse();
            calls++;
            return CreateRefusal("CURRENCY_NOT_SUPPORTED", "Currency code is not currently supported.");
        });
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.CreatePaymentSessionAsync(CreateSavingRequest(isSavingOptional: true));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("Currency code is not currently supported.");
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task AccountThatMayNotSave_TellsTheCustomerInTheAccountPortal()
    {
        List<(string? RequestId, bool Saves)> orders = [];
        using var handler = CreateSavingRefusedHandler(orders);
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.CreateVaultSetupSessionAsync(new VaultSetupRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "buyer@example.com",
            ReturnUrl = "https://shop.example.com/return",
            CancelUrl = "https://shop.example.com/cancel"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("PayPal cannot save your account in this shop. Please use another payment method.");
    }

    [Fact]
    public async Task RefusedPayment_GivesTheReasonOfPayPal_AndIsNotDefinitive()
    {
        var invoiceId = Guid.NewGuid();
        using var handler = CreateOrderHandler(
            OrderJson("APPROVED", invoiceId.ToString()),
            () => CreateRefusal("ORDER_NOT_APPROVED", "Payer has not yet approved the Order for payment."));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var result = await provider.ProcessPaymentAsync(CreateProcessRequest(invoiceId));

        result.ErrorMessage.ShouldBe("Payer has not yet approved the Order for payment.");
        result.ErrorCode.ShouldBe("422");
        result.IsDefinitive.ShouldBeFalse();
    }

    [Fact]
    public async Task RefusedRefundCaptureAndVoid_GiveStaffTheReasonOfPayPal()
    {
        const string reason = "The refund amount must be less than or equal to the capture amount that has not yet been refunded.";
        using var handler = new StubHttpMessageHandler((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""")
                : CreateRefusal("REFUND_AMOUNT_EXCEEDED", reason));
        var provider = await CreateConfiguredProviderAsync(handler, wireSdkClient: true);

        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "CAP-1",
            Amount = 31m,
            CurrencyCode = "GBP"
        });
        refund.ErrorMessage.ShouldBe(reason);
        refund.IsRefused.ShouldBeTrue();

        (await provider.CapturePaymentAsync(new PaymentCaptureRequest { TransactionId = "AUTH-1" })).ErrorMessage.ShouldBe(reason);
        (await provider.VoidPaymentAsync("AUTH-1")).ErrorMessage.ShouldBe(reason);
    }

    private static ExpressCheckoutRequest CreateExpressRequest(Guid invoiceId) => new()
    {
        BasketId = Guid.NewGuid(),
        MethodAlias = "paypal",
        PaymentToken = "ORDER-1",
        Amount = 50m,
        Currency = "GBP",
        CustomerData = new ExpressCheckoutCustomerData { Email = "buyer@example.com", FullName = "Buyer" },
        ProviderData = new Dictionary<string, string> { ["invoiceId"] = invoiceId.ToString() }
    };

    private static ChargeVaultedMethodRequest CreateVaultedChargeRequest() => new()
    {
        InvoiceId = Guid.NewGuid(),
        CustomerId = Guid.NewGuid(),
        ProviderMethodId = "vault_tok",
        Amount = 50m,
        CurrencyCode = "GBP",
        IdempotencyKey = "attempt-1"
    };

    private static string OrderJson(string status, string? customId, string? captureStatus = null)
    {
        var customIdJson = customId == null ? string.Empty : $"\"custom_id\": \"{customId}\",";
        var paymentsJson = captureStatus == null
            ? string.Empty
            : $$"""
              , "payments": { "captures": [ { "id": "CAP-1", "status": "{{captureStatus}}", "amount": { "currency_code": "GBP", "value": "50.00" } } ] }
              """;

        return $$"""
            {
              "id": "ORDER-1",
              "intent": "CAPTURE",
              "status": "{{status}}",
              "purchase_units": [
                { "reference_id": "default", {{customIdJson}} "amount": { "currency_code": "GBP", "value": "50.00" } {{paymentsJson}} }
              ]
            }
            """;
    }

    private static HttpResponseMessage CreateFailure(string failure) => failure switch
    {
        "connection-lost" => throw new HttpRequestException("Connection reset"),
        "timeout" => throw new TaskCanceledException("The request timed out"),
        "unparseable" => JsonResponse(HttpStatusCode.Created, "<html>gateway</html>"),
        _ => JsonResponse((HttpStatusCode)int.Parse(failure), """{"name":"ERROR","message":"Request failed","debug_id":"d1"}""")
    };

    private static PaymentRequest CreateSavingRequest(bool isSavingOptional) => new()
    {
        InvoiceId = Guid.NewGuid(),
        Amount = 25m,
        Currency = "GBP",
        ReturnUrl = "https://shop.example.com/return",
        CancelUrl = "https://shop.example.com/cancel",
        CustomerId = Guid.NewGuid(),
        SavePaymentMethod = true,
        IsSavingOptional = isSavingOptional
    };

    private static HttpResponseMessage TokenResponse() =>
        JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""");

    /// <summary>The answers of the sandbox for a business account without the right to save payment methods.</summary>
    private static StubHttpMessageHandler CreateSavingRefusedHandler(List<(string? RequestId, bool Saves)> orders) => new((req, body) =>
    {
        const string issue = "NOT_ENABLED_TO_VAULT_PAYMENT_SOURCE";
        const string description = "The API caller or the merchant on whose behalf the API call is initiated is not allowed to vault the given source. Please contact PayPal customer support for assistance.";
        var path = req.RequestUri!.AbsolutePath;
        if (path.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)) return TokenResponse();
        if (path.EndsWith("/v3/vault/setup-tokens", StringComparison.Ordinal))
        {
            return JsonResponse(
                HttpStatusCode.Forbidden,
                $$"""{"name":"NOT_AUTHORIZED","message":"Authorization failed due to insufficient permissions.","details":[{"issue":"{{issue}}","description":"{{description}}"}],"debug_id":"d1"}""");
        }

        var saves = body!.Contains("store_in_vault", StringComparison.Ordinal);
        orders.Add((req.Headers.TryGetValues("PayPal-Request-Id", out var ids) ? ids.Single() : null, saves));
        return saves
            ? CreateRefusal(issue, description)
            : JsonResponse(HttpStatusCode.Created, $$"""{"id":"ORDER-{{orders.Count}}","status":"PAYER_ACTION_REQUIRED"}""");
    });

    private static HttpResponseMessage CreateRefusal(string issue, string description) => JsonResponse(
        HttpStatusCode.UnprocessableEntity,
        $$"""
        {
          "name": "UNPROCESSABLE_ENTITY",
          "details": [ { "issue": "{{issue}}", "description": "{{description}}" } ],
          "message": "The requested action could not be performed, semantically incorrect, or failed business validation.",
          "debug_id": "3fc230ceac4f5"
        }
        """);

    private static StubHttpMessageHandler CreateOrderHandler(
        string existingOrderJson,
        Func<HttpResponseMessage> capture,
        Func<string?, HttpResponseMessage>? patch = null) => new((req, body) =>
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
        {
            return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_sdk","token_type":"Bearer","expires_in":3600}""");
        }

        if (path.EndsWith("/v2/checkout/orders/ORDER-1/capture", StringComparison.Ordinal))
        {
            return capture();
        }

        return req.Method == HttpMethod.Get
            ? JsonResponse(HttpStatusCode.OK, existingOrderJson)
            : patch?.Invoke(body) ?? new HttpResponseMessage(HttpStatusCode.NoContent);
    });

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return responder(request, body);
        }
    }
}
