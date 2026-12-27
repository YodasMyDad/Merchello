using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Pay.API.WebStore.ChargePermission;
using Amazon.Pay.API.WebStore.Dispute;
using Amazon.Pay.API.WebStore.Interfaces;
using Amazon.Pay.API.WebStore.Types;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.AmazonPay;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;
using AmazonCurrency = Amazon.Pay.API.Types.Currency;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Regression tests for A5d gateway fixes:
/// - Mollie failed refunds reported even during an active chargeback (emitting both RefundEntries and DisputeEntries);
/// - Amazon Pay CHARGEBACK/DISPUTE SNS IPN handling via IDisputesClient.GetDispute;
/// - Buckaroo SEPA Direct Debit reversals/stornos/rejects (C501/C502) mapped to DisputeResolved("lost") and skipped in capture lookups.
/// </summary>
public class GatewayDisputesAndReversalsTests
{
    private static readonly CurrencyService CurrencyService = new(Options.Create(new MerchelloSettings()));

    [Fact]
    public async Task Mollie_FailedRefundDuringActiveChargeback_ReportsBothRefundFailedAndDisputeEntry()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/chargebacks", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new
                {
                    _embedded = new
                    {
                        chargebacks = new[]
                        {
                            new
                            {
                                id = "chb_active_1",
                                amount = new { value = "50.00", currency = "EUR" },
                                createdAt = "2026-04-01T10:00:00+00:00",
                                reason = new { code = "MD06", description = "Refund request by end customer" }
                            }
                        }
                    }
                });
            }

            return JsonResponse(new
            {
                id = "tr_mollie_cb_1",
                status = "paid",
                amount = new { value = "100.00", currency = "EUR" },
                amountRefunded = new { value = "0.00", currency = "EUR" },
                amountChargedBack = new { value = "50.00", currency = "EUR" },
                metadata = new { invoiceId = invoiceId.ToString() },
                _embedded = new
                {
                    refunds = new[]
                    {
                        new
                        {
                            id = "re_failed_during_cb",
                            status = "failed",
                            amount = new { value = "25.00", currency = "EUR" },
                            createdAt = "2026-04-01T11:00:00+00:00",
                            metadata = new { source = "merchello" }
                        }
                    }
                }
            });
        });

        using var httpClient = new HttpClient(handler);
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var provider = new MolliePaymentProvider(
            NullLogger<MolliePaymentProvider>.Instance,
            CurrencyService,
            httpFactory.Object);

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = "test_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM",
            ["isTestMode"] = "true"
        }));

        var result = await provider.ProcessWebhookAsync("id=tr_mollie_cb_1", new Dictionary<string, string>());

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.EventType.ShouldBe(WebhookEventType.RefundFailed);
        result.RefundEntries.ShouldNotBeNull();
        result.RefundEntries!.Single().TransactionId.ShouldBe("re_failed_during_cb");
        result.DisputeEntries.ShouldNotBeNull();
        result.DisputeEntries!.Single().DisputeId.ShouldBe("chb_active_1");
        result.DisputeEntries[0].Outcome.ShouldBe("lost");
        result.EventId.ShouldNotBeNull();
        result.EventId!.ShouldContain("re_failed_during_cb:failed");
        result.EventId.ShouldContain(":chargebacks:");
    }

    [Theory]
    [InlineData("ActionRequired", null, WebhookEventType.DisputeOpened, null)]
    [InlineData("UnderReview", null, WebhookEventType.DisputeOpened, null)]
    [InlineData("Resolved", "MerchantWon", WebhookEventType.DisputeResolved, "won")]
    [InlineData("Resolved", "NoFault", WebhookEventType.DisputeResolved, "won")]
    [InlineData("Resolved", "BuyerWon", WebhookEventType.DisputeResolved, "lost")]
    [InlineData("Closed", "OtherReason", WebhookEventType.DisputeResolved, "resolved_unknown")]
    public async Task AmazonPay_ChargebackIpn_FetchesDisputeAndMapsLifecycle(
        string disputeState,
        string? resolution,
        WebhookEventType expectedEventType,
        string? expectedOutcome)
    {
        var invoiceId = Guid.NewGuid();
        var clientMock = new Mock<IWebStoreClient>();
        var disputesMock = clientMock.As<IDisputesClient>();

        var statusDetails = new StatusDetails();
        SetProp(statusDetails, "State", disputeState);
        SetProp(statusDetails, "Resolution", resolution);
        SetProp(statusDetails, "ReasonCode", "Chargeback");
        SetProp(statusDetails, "ReasonDescription", "Buyer filed dispute");
        SetProp(statusDetails, "LastUpdatedTimestamp", new DateTime(2026, 4, 2, 12, 0, 0, DateTimeKind.Utc));

        var disputeResponse = new DisputeResponse();
        SetProp(disputeResponse, "Status", 200);
        SetProp(disputeResponse, "DisputeId", "S01-DSP-12345");
        SetProp(disputeResponse, "ChargeId", "S01-CHG-99999");
        SetProp(disputeResponse, "FilingReason", "ProductNotReceived");
        SetProp(disputeResponse, "DisputeAmount", new Price(75.50m, AmazonCurrency.USD));
        SetProp(disputeResponse, "StatusDetails", statusDetails);

        disputesMock
            .Setup(c => c.GetDispute("S01-DSP-12345", It.IsAny<Dictionary<string, string>>()))
            .Returns(disputeResponse);

        var permResponse = new ChargePermissionResponse();
        SetProp(permResponse, "Status", 200);
        SetProp(permResponse, "MerchantMetadata", new MerchantMetadata { MerchantReferenceId = invoiceId.ToString() });

        clientMock
            .Setup(c => c.GetChargePermission("S01-CP-555", It.IsAny<Dictionary<string, string>>()))
            .Returns(permResponse);

        var provider = await CreateAmazonPayProviderAsync(clientMock.Object);

        var snsPayload = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = "sns-msg-1",
            TopicArn = "arn:aws:sns:us-east-1:123456789012:amazon-pay",
            Message = JsonSerializer.Serialize(new
            {
                ObjectType = "CHARGEBACK",
                ObjectId = "S01-DSP-12345",
                ChargePermissionId = "S01-CP-555",
                NotificationType = "STATE_CHANGE",
                NotificationId = "notif-dsp-1"
            })
        });

        var result = await provider.ProcessWebhookAsync(snsPayload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.EventType.ShouldBe(expectedEventType);
        result.DisputeOutcome.ShouldBe(expectedOutcome);
        result.TransactionId.ShouldBe("S01-DSP-12345");
        result.OriginalTransactionId.ShouldBe("S01-CHG-99999");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(75.50m);
        result.CurrencyCode.ShouldBe("USD");
        result.Reason.ShouldBe("Buyer filed dispute");
        result.OccurredAtUtc.ShouldBe(new DateTime(2026, 4, 2, 12, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task AmazonPay_DisputeLookupFailure_ReturnsFailureForSnsRetry()
    {
        var clientMock = new Mock<IWebStoreClient>();
        var disputesMock = clientMock.As<IDisputesClient>();
        var failedDispute = new DisputeResponse();
        SetProp(failedDispute, "Status", 503);
        disputesMock
            .Setup(c => c.GetDispute("S01-DSP-FAIL", It.IsAny<Dictionary<string, string>>()))
            .Returns(failedDispute);

        var provider = await CreateAmazonPayProviderAsync(clientMock.Object);
        var snsPayload = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = "sns-msg-fail",
            Message = JsonSerializer.Serialize(new
            {
                ObjectType = "CHARGEBACK",
                ObjectId = "S01-DSP-FAIL",
                NotificationId = "notif-fail-1"
            })
        });

        var result = await provider.ProcessWebhookAsync(snsPayload, new Dictionary<string, string>());

        result.Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData("C501", "storno", "MD06", "Refund request by end customer")]
    [InlineData("C502", "reversal", "AM04", "Insufficient funds")]
    public async Task Buckaroo_SepaReversalOrReject_MapsToDisputeLostAndSkippedInCaptures(
        string transactionType,
        string relationType,
        string subCode,
        string subDescription)
    {
        var invoiceId = Guid.NewGuid();
        var provider = await CreateBuckarooProviderAsync(new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("ORIG_TX_1", StringComparison.Ordinal))
            {
                return JsonResponse(new
                {
                    Key = "ORIG_TX_1",
                    Status = new { Code = new { Code = 190 } },
                    RelatedTransactions = new[]
                    {
                        new { RelationType = relationType, RelatedTransactionKey = "REV_TX_1" }
                    }
                });
            }

            throw new InvalidOperationException($"Unexpected HTTP call to {url}");
        }));

        var pushPayload = JsonSerializer.Serialize(new
        {
            Transaction = new
            {
                Key = "REV_TX_1",
                Invoice = invoiceId.ToString("N"),
                TransactionType = transactionType,
                Currency = "EUR",
                AmountCredit = 49.95m,
                Status = new
                {
                    Code = new { Code = 190, Description = "Success" },
                    SubCode = new { Code = subCode, Description = subDescription },
                    DateTime = "2026-04-03T09:30:00Z"
                },
                RelatedTransactions = new[]
                {
                    new { RelationType = relationType, RelatedTransactionKey = "ORIG_TX_1" }
                }
            }
        });

        var webhook = await provider.ProcessWebhookAsync(pushPayload, new Dictionary<string, string>());

        webhook.Success.ShouldBeTrue(webhook.ErrorMessage);
        webhook.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        webhook.DisputeOutcome.ShouldBe("lost");
        webhook.TransactionId.ShouldBe("REV_TX_1");
        webhook.OriginalTransactionId.ShouldBe("ORIG_TX_1");
        webhook.InvoiceId.ShouldBe(invoiceId);
        webhook.Amount.ShouldBe(49.95m);
        webhook.CurrencyCode.ShouldBe("EUR");
        webhook.Reason.ShouldBe($"{subCode}: {subDescription}");
        webhook.OccurredAtUtc.ShouldBe(new DateTime(2026, 4, 3, 9, 30, 0, DateTimeKind.Utc));

        // Capture lookup must skip reversal/storno related transactions without calling Status for REV_TX_1
        var captureLookup = await provider.GetCapturedAsync(new PaymentCaptureRequest
        {
            TransactionId = "ORIG_TX_1",
            Amount = 49.95m,
            CurrencyCode = "EUR"
        });
        captureLookup.IsKnown.ShouldBeTrue();
        captureLookup.AmountCaptured.ShouldBe(0m);
        captureLookup.TransactionId.ShouldBeNull();
    }

    private static void SetProp(object target, string propertyName, object? value)
    {
        var prop = target.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        prop.ShouldNotBeNull($"Property '{propertyName}' not found on {target.GetType().Name}.");
        prop.SetValue(target, value);
    }

    private static async Task<AmazonPayPaymentProvider> CreateAmazonPayProviderAsync(IWebStoreClient client)
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportPkcs8PrivateKeyPem();

        var provider = new AmazonPayPaymentProvider(
            NullLogger<AmazonPayPaymentProvider>.Instance,
            CurrencyService)
        {
            WebStoreClientFactory = _ => client
        };

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["publicKeyId"] = "SANDBOX-TEST-PUBLIC-KEY",
            ["privateKey"] = privateKeyPem,
            ["storeId"] = "amzn1.application-oa2-client.test",
            ["region"] = "NA",
            ["isTestMode"] = "true"
        }));

        return provider;
    }

    private static async Task<BuckarooPaymentProvider> CreateBuckarooProviderAsync(HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler);
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var provider = new BuckarooPaymentProvider(
            NullLogger<BuckarooPaymentProvider>.Instance,
            CurrencyService,
            httpFactory.Object);

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "TEST_SITE_KEY",
            ["secretKey"] = "TEST_SECRET_KEY",
            ["isTestMode"] = "true"
        }));

        return provider;
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
