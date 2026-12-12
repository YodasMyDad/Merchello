using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Braintree;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Post-audit SF-2 / SF-3: gateways retry webhook deliveries for hours or days (Mollie ~26 h, Braintree 24 h,
/// Klarna up to 12 h apart, Worldpay up to a week) and the event-creation timestamp never changes between
/// attempts, so a retried delivery of an old event must still validate. Replay is handled by event-id dedupe
/// (see <see cref="PostAuditWebhookRetryReplayDedupeTests"/>), not by an age window.
/// </summary>
public class PostAuditWebhookRetryFreshnessTests
{
    private const string MollieSigningSecret = "whsec_mollie_post_audit";
    private const string WorldPaySecret = "wp_post_audit_secret";
    private const string KlarnaSecret = "klarna-post-audit-secret";
    private const string BraintreePublicKey = "bt_post_audit_public";
    private const string BraintreePrivateKey = "bt_post_audit_private";

    // =====================================================
    // Mollie Next-Gen (signed JSON)
    // =====================================================

    [Theory]
    [InlineData(2)]
    [InlineData(72)]
    public async Task SF2_Mollie_NextGen_AcceptsRetriedDeliveryOfOldSignedEvent(int hoursOld)
    {
        var provider = await CreateMollieProviderAsync(MollieSigningSecret, (_, _) =>
            throw new InvalidOperationException("Next-Gen signature validation must not call the Mollie API."));

        var payload = BuildMollieEvent(DateTimeOffset.UtcNow.AddHours(-hoursOld).ToString("O"));

        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = ComputeMollieSignature(payload, MollieSigningSecret)
        })).ShouldBeTrue($"a validly signed Mollie event created {hoursOld}h ago is a legitimate retried delivery");
    }

    [Fact]
    public async Task SF2_Mollie_NextGen_StillRejectsFarFutureUnparseableTimestampAndBadSignature()
    {
        var provider = await CreateMollieProviderAsync(MollieSigningSecret, (_, _) =>
            throw new InvalidOperationException("Next-Gen signature validation must not call the Mollie API."));

        var futurePayload = BuildMollieEvent(DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        (await provider.ValidateWebhookAsync(futurePayload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = ComputeMollieSignature(futurePayload, MollieSigningSecret)
        })).ShouldBeFalse("createdAt one hour in the future is implausible");

        var unparseablePayload = BuildMollieEvent("not-a-timestamp");
        (await provider.ValidateWebhookAsync(unparseablePayload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = ComputeMollieSignature(unparseablePayload, MollieSigningSecret)
        })).ShouldBeFalse("an unparseable createdAt stays rejected");

        var oldPayload = BuildMollieEvent(DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));
        (await provider.ValidateWebhookAsync(oldPayload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = ComputeMollieSignature(oldPayload, "some-other-secret")
        })).ShouldBeFalse("a wrongly signed Next-Gen body stays rejected");

        (await provider.ValidateWebhookAsync(oldPayload, new Dictionary<string, string>()))
            .ShouldBeFalse("unsigned JSON stays rejected");
    }

    // =====================================================
    // Mollie Classic (unsigned form body, verified by API fetch) with the optional signing secret configured
    // =====================================================

    [Fact]
    public async Task SF3_Mollie_ClassicWebhook_WithSigningSecretConfigured_ValidatesViaAuthoritativeApiFetch()
    {
        var fetchedPaths = new List<string>();
        var provider = await CreateMollieProviderAsync(MollieSigningSecret, (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            fetchedPaths.Add(path);

            if (path.EndsWith("/payments/tr_known123", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"id":"tr_known123","status":"paid"}""");
            }

            if (path.EndsWith("/payment-links/pl_known123", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"resource":"payment-link","id":"pl_known123"}""");
            }

            return JsonResponse(HttpStatusCode.NotFound, """{"status":404,"title":"Not Found"}""");
        });

        // The provider registers a classic per-payment webhookUrl on every payment, so Mollie keeps sending
        // unsigned id=tr_... posts even when the merchant also configured a Next-Gen signing secret.
        (await provider.ValidateWebhookAsync("id=tr_known123", new Dictionary<string, string>()))
            .ShouldBeTrue("classic payment webhooks are verified by fetching the payment from Mollie");
        (await provider.ValidateWebhookAsync("id=pl_known123", new Dictionary<string, string>()))
            .ShouldBeTrue("classic payment-link webhooks are verified by fetching the payment link from Mollie");
        fetchedPaths.ShouldContain(p => p.EndsWith("/payments/tr_known123", StringComparison.Ordinal));
        fetchedPaths.ShouldContain(p => p.EndsWith("/payment-links/pl_known123", StringComparison.Ordinal));

        (await provider.ValidateWebhookAsync("id=tr_unknown999", new Dictionary<string, string>()))
            .ShouldBeFalse("an id Mollie does not know is rejected");
        (await provider.ValidateWebhookAsync("id=not_a_mollie_id", new Dictionary<string, string>()))
            .ShouldBeFalse("a malformed id is rejected without trusting the body");

        // Unsigned / wrongly signed JSON is still rejected.
        var json = BuildMollieEvent(DateTimeOffset.UtcNow.ToString("O"));
        (await provider.ValidateWebhookAsync(json, new Dictionary<string, string>())).ShouldBeFalse();
        (await provider.ValidateWebhookAsync(json, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = ComputeMollieSignature(json, "some-other-secret")
        })).ShouldBeFalse();
    }

    // =====================================================
    // Worldpay
    // =====================================================

    [Theory]
    [InlineData(2)]
    [InlineData(72)]
    public async Task SF2_WorldPay_AcceptsRetriedDeliveryOfOldSignedEvent(int hoursOld)
    {
        var provider = await CreateWorldPayProviderAsync();
        var payload = BuildWorldPayEvent(DateTimeOffset.UtcNow.AddHours(-hoursOld).ToString("O"));

        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Event-Signature"] = ComputeWorldPaySignature(payload, WorldPaySecret)
        })).ShouldBeTrue($"a validly signed Worldpay event from {hoursOld}h ago is a legitimate retried delivery");
    }

    [Fact]
    public async Task SF2_WorldPay_StillRejectsFarFutureUnparseableTimestampAndBadSignature()
    {
        var provider = await CreateWorldPayProviderAsync();

        var futurePayload = BuildWorldPayEvent(DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        (await provider.ValidateWebhookAsync(futurePayload, new Dictionary<string, string>
        {
            ["Event-Signature"] = ComputeWorldPaySignature(futurePayload, WorldPaySecret)
        })).ShouldBeFalse("eventTimestamp one hour in the future is implausible");

        var unparseablePayload = BuildWorldPayEvent("not-a-timestamp");
        (await provider.ValidateWebhookAsync(unparseablePayload, new Dictionary<string, string>
        {
            ["Event-Signature"] = ComputeWorldPaySignature(unparseablePayload, WorldPaySecret)
        })).ShouldBeFalse("an unparseable eventTimestamp stays rejected");

        var oldPayload = BuildWorldPayEvent(DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));
        (await provider.ValidateWebhookAsync(oldPayload, new Dictionary<string, string>
        {
            ["Event-Signature"] = ComputeWorldPaySignature(oldPayload, "some-other-secret")
        })).ShouldBeFalse("a wrongly signed body stays rejected");
    }

    // =====================================================
    // Braintree
    // =====================================================

    [Theory]
    [InlineData(2)]
    [InlineData(72)]
    public async Task SF2_Braintree_AcceptsRetriedDeliveryOfOldSignedNotification(int hoursOld)
    {
        var provider = await CreateBraintreeProviderAsync();
        var payload = BuildBraintreePayload(DateTime.UtcNow.AddHours(-hoursOld));

        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["bt_signature"] = ComputeBraintreeSignature(payload, BraintreePrivateKey)
        })).ShouldBeTrue($"a validly signed Braintree notification triggered {hoursOld}h ago is a legitimate hourly resend");
    }

    [Fact]
    public async Task SF2_Braintree_StillRejectsFarFutureTimestampAndBadSignature()
    {
        var provider = await CreateBraintreeProviderAsync();

        // Sanity: a current notification signed the same way validates, so the rejections below are not
        // caused by the test's own signing helper.
        var currentPayload = BuildBraintreePayload(DateTime.UtcNow);
        (await provider.ValidateWebhookAsync(currentPayload, new Dictionary<string, string>
        {
            ["bt_signature"] = ComputeBraintreeSignature(currentPayload, BraintreePrivateKey)
        })).ShouldBeTrue();

        var futurePayload = BuildBraintreePayload(DateTime.UtcNow.AddHours(1));
        (await provider.ValidateWebhookAsync(futurePayload, new Dictionary<string, string>
        {
            ["bt_signature"] = ComputeBraintreeSignature(futurePayload, BraintreePrivateKey)
        })).ShouldBeFalse("a notification timestamp one hour in the future is implausible");

        var oldPayload = BuildBraintreePayload(DateTime.UtcNow.AddHours(-2));
        (await provider.ValidateWebhookAsync(oldPayload, new Dictionary<string, string>
        {
            ["bt_signature"] = ComputeBraintreeSignature(oldPayload, "some-other-private-key")
        })).ShouldBeFalse("a wrongly signed notification stays rejected");
    }

    // =====================================================
    // Klarna
    // =====================================================

    [Theory]
    [InlineData(2)]
    [InlineData(72)]
    public async Task SF2_Klarna_AcceptsRetriedDeliveryOfOldSignedEvent(int hoursOld)
    {
        using var klarna = await CreateKlarnaProviderAsync();
        var payload = BuildKlarnaEvent(DateTimeOffset.UtcNow.AddHours(-hoursOld).ToString("O"));

        (await klarna.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(payload, KlarnaSecret)
        })).ShouldBeTrue($"Klarna retries carry the same body, so an event that occurred {hoursOld}h ago must validate");
    }

    [Fact]
    public async Task SF2_Klarna_StillRejectsFarFutureUnparseableTimestampAndBadSignature()
    {
        using var klarna = await CreateKlarnaProviderAsync();

        var futurePayload = BuildKlarnaEvent(DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        (await klarna.ValidateWebhookAsync(futurePayload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(futurePayload, KlarnaSecret)
        })).ShouldBeFalse("occurred_at one hour in the future is implausible");

        var unparseablePayload = BuildKlarnaEvent("not-a-timestamp");
        (await klarna.ValidateWebhookAsync(unparseablePayload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(unparseablePayload, KlarnaSecret)
        })).ShouldBeFalse("an unparseable occurred_at stays rejected");

        var oldPayload = BuildKlarnaEvent(DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));
        (await klarna.ValidateWebhookAsync(oldPayload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex(oldPayload, "some-other-secret")
        })).ShouldBeFalse("a wrongly signed body stays rejected");

        (await klarna.ValidateWebhookAsync(oldPayload, new Dictionary<string, string>()))
            .ShouldBeFalse("a missing Klarna-Signature stays rejected");
    }

    [Theory]
    [InlineData("Klarna-Timestamp")]
    [InlineData("Klarna-Webhook-Timestamp")]
    public async Task SF2_Klarna_SignatureCoversRawBodyOnly_AndUnsignedTimestampHeaderCannotFailAValidWebhook(string headerName)
    {
        using var klarna = await CreateKlarnaProviderAsync();
        var payload = BuildKlarnaEvent(DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));
        var rawBodySignature = KlarnaPaymentProvider.ComputeHmacSha256Hex(payload, KlarnaSecret);

        // Klarna documents HMAC-SHA256 over the raw request body only. A timestamp header is not part of the
        // scheme and is not authenticated, so whatever it contains must not change the outcome.
        var currentTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        (await klarna.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = rawBodySignature,
            [headerName] = currentTimestamp
        })).ShouldBeTrue("a raw-body signature must validate when a timestamp header is present");

        (await klarna.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = rawBodySignature,
            [headerName] = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeSeconds().ToString()
        })).ShouldBeTrue("an old unsigned timestamp header must not fail a validly signed webhook");

        (await klarna.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Klarna-Signature"] = KlarnaPaymentProvider.ComputeHmacSha256Hex($"{currentTimestamp}.{payload}", KlarnaSecret),
            [headerName] = currentTimestamp
        })).ShouldBeFalse("a signature over '{timestamp}.{body}' is not Klarna's documented scheme");
    }

    // =====================================================
    // Helpers
    // =====================================================

    private static ICurrencyService CreateCurrencyService(string storeCurrencyCode) =>
        new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = storeCurrencyCode }));

    private static async Task<MolliePaymentProvider> CreateMollieProviderAsync(
        string signingSecret,
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler)
    {
        var provider = new MolliePaymentProvider(
            NullLogger<MolliePaymentProvider>.Instance,
            CreateCurrencyService("EUR"),
            CreateHttpClientFactory(handler));

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = "test_mollie_api_key",
            ["webhookSigningSecret"] = signingSecret
        }, isTestMode: true));

        return provider;
    }

    private static string BuildMollieEvent(string createdAt) =>
        JsonSerializer.Serialize(new
        {
            resource = "event",
            id = "event_post_audit_1",
            type = "payment.paid",
            entityId = "tr_post_audit_1",
            createdAt
        });

    private static string ComputeMollieSignature(string payload, string secret) =>
        $"sha256={Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()}";

    private static async Task<WorldPayPaymentProvider> CreateWorldPayProviderAsync()
    {
        var provider = new WorldPayPaymentProvider(
            NullLogger<WorldPayPaymentProvider>.Instance,
            CreateCurrencyService("GBP"),
            CreateHttpClientFactory((_, _) =>
                throw new InvalidOperationException("Worldpay webhook validation must not call the network.")));

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["serviceKey"] = "svc",
            ["clientKey"] = "cli",
            ["merchantEntity"] = "entity",
            ["webhookSecret"] = WorldPaySecret
        }, isTestMode: true));

        return provider;
    }

    private static string BuildWorldPayEvent(string eventTimestamp) =>
        JsonSerializer.Serialize(new
        {
            eventId = "evt_wp_post_audit_1",
            eventTimestamp,
            eventDetails = new
            {
                classification = "information",
                type = "sentForSettlement",
                transactionReference = "11111111-1111-1111-1111-111111111111",
                paymentId = "pay_post_audit_1"
            }
        });

    private static string ComputeWorldPaySignature(string payload, string secret) =>
        $"1/SHA256/{Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()}";

    private static async Task<BraintreePaymentProvider> CreateBraintreeProviderAsync()
    {
        var provider = new BraintreePaymentProvider(NullLogger<BraintreePaymentProvider>.Instance);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_post_audit_merchant",
            ["publicKey"] = BraintreePublicKey,
            ["privateKey"] = BraintreePrivateKey
        }, isTestMode: true));

        return provider;
    }

    /// <summary>
    /// Builds a bt_payload exactly as Braintree does (base64 of the notification XML), with a chosen trigger time.
    /// </summary>
    private static string BuildBraintreePayload(DateTime timestampUtc)
    {
        var xml =
            $"<notification><timestamp type=\"datetime\">{timestampUtc:yyyy-MM-ddTHH:mm:ssZ}</timestamp>" +
            "<kind>check</kind><subject><check type=\"boolean\">true</check></subject></notification>";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));
    }

    /// <summary>
    /// Signs a bt_payload with the Braintree SDK's own hasher: "{publicKey}|{HMAC(privateKey, payload)}".
    /// </summary>
    private static string ComputeBraintreeSignature(string payload, string privateKey)
    {
        var hmac = new global::Braintree.Sha1Hasher().HmacHash(privateKey, payload).Trim().ToLowerInvariant();
        return $"{BraintreePublicKey}|{hmac}";
    }

    private static async Task<KlarnaPaymentProvider> CreateKlarnaProviderAsync()
    {
        var klarna = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, CreateCurrencyService("EUR"));
        await klarna.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "u",
            ["password"] = "p",
            ["webhookSecret"] = KlarnaSecret
        }));

        return klarna;
    }

    private static string BuildKlarnaEvent(string occurredAt) =>
        JsonSerializer.Serialize(new
        {
            event_type = "ORDER_CAPTURED",
            order_id = "kl_ord_post_audit_1",
            occurred_at = occurredAt
        });

    private static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, string?, HttpResponseMessage> handler)
    {
        var client = new HttpClient(new DelegateHttpMessageHandler(handler));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);
        return factory.Object;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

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
