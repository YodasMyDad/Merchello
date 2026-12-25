using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Core.Payments.Providers.Opayo;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Payments.Providers.Quickpay;
using Merchello.Core.Payments.Providers.Revolut;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PaypalServerSdk.Standard;
using PaypalServerSdk.Standard.Authentication;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// What each gateway is sent for a capture of 40.00 EUR out of 100.00, and what its answers are taken for.
/// </summary>
public class GatewayCaptureTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";
    private readonly List<(HttpMethod Method, string Path, string? Body, string? Key)> _requests = [];
    private readonly CurrencyService _currencies = new(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" }));
    private HttpStatusCode _captureStatus = HttpStatusCode.OK;
    private string _captureAnswer = "{}";
    private Exception? _failure;
    private Func<string, string> _lookup = _ => "{}";

    private static PaymentCaptureRequest Request(string gateway) => new()
    {
        TransactionId = gateway == "worldpay" ? "api:authorizedLink" : "pay_1",
        Amount = 40m,
        AuthorizedAmount = 100m,
        CurrencyCode = "EUR",
        IdempotencyKey = Key
    };

    [Theory]
    [InlineData("stripe", "Idempotency-Key")]
    [InlineData("paypal", "PayPal-Request-Id")]
    [InlineData("klarna", "Klarna-Idempotency-Key")]
    [InlineData("kustom", "Kustom-Idempotency-Key")]
    [InlineData("nets", "Idempotency-Key")]
    [InlineData("mollie", "Idempotency-Key")]
    public async Task TheKeyGoesToTheGateway(string gateway, string header)
    {
        _keyHeader = header;
        _lookup = _ => OpenOrder(gateway);
        var provider = await CreateAsync(gateway);

        await provider.CapturePaymentAsync(Request(gateway));
        await provider.CapturePaymentAsync(Request(gateway));

        var keys = _requests.Where(r => IsCapture(r.Method, r.Path)).Select(r => r.Key).ToList();
        keys.Count.ShouldBe(2);
        keys[0].ShouldNotBeNull().ShouldContain(Key);
        keys[1].ShouldBe(keys[0]);
        provider.CaptureKeyLifetime.ShouldNotBeNull();
    }

    [Theory]
    [MemberData(nameof(Gateways))]
    public async Task NoClearAnswer_IsNotCalledFailed(string gateway)
    {
        var provider = await CreateAsync(gateway);
        _lookup = _ => OpenOrder(gateway);

        _captureStatus = HttpStatusCode.ServiceUnavailable;
        (await provider.CapturePaymentAsync(Request(gateway))).ErrorCode.ShouldBe(PaymentCaptureErrorCodes.OutcomeUnknown);

        _failure = new HttpRequestException("The connection was lost.");
        (await provider.CapturePaymentAsync(Request(gateway))).ErrorCode.ShouldBe(PaymentCaptureErrorCodes.OutcomeUnknown);
        _requests.ShouldContain(r => IsCapture(r.Method, r.Path));
    }

    [Theory]
    [MemberData(nameof(Gateways))]
    public async Task ARefusal_IsAFailure(string gateway)
    {
        var provider = await CreateAsync(gateway);
        _lookup = _ => OpenOrder(gateway);
        _captureStatus = HttpStatusCode.BadRequest;
        _captureAnswer = """{"error":{"type":"invalid_request_error","message":"Not capturable."}}""";

        var result = await provider.CapturePaymentAsync(Request(gateway));

        _requests.ShouldContain(r => IsCapture(r.Method, r.Path));
        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldNotBe(PaymentCaptureErrorCodes.OutcomeUnknown);
    }

    /// <summary>
    /// The gateways document these as "in progress", "conflict" or "outcome pending", or say nothing about what became of
    /// the capture.
    /// </summary>
    [Theory]
    [MemberData(nameof(Gateways))]
    public async Task AnAnswerThatDoesNotSayThatNothingWasCaptured_IsNotARefusal(string gateway)
    {
        var provider = await CreateAsync(gateway);
        _lookup = _ => OpenOrder(gateway);
        foreach (var status in (int[])[406, 409, 425, 429])
        {
            _captureStatus = (HttpStatusCode)status;
            _captureAnswer = """{"message":"Not now","code":"0"}""";

            (await provider.CapturePaymentAsync(Request(gateway))).ErrorCode.ShouldBe(PaymentCaptureErrorCodes.OutcomeUnknown, $"{gateway} {status}");
        }
    }

    /// <summary>Nexi documents no outcome for 402, only names of error codes: https://developer.nexigroup.com/nexi-checkout/en-EU/api/</summary>
    [Theory]
    [InlineData("1001", false)] // OverCharge
    [InlineData("1010", false)] // ReservationExpired
    [InlineData("1020", false)] // PaymentMethodChargeFailed
    [InlineData("1008", true)] // AlreadyCharged
    [InlineData("0", true)]
    public async Task ANets402_IsReadByItsCode(string code, bool isUnknown)
    {
        var provider = await CreateAsync("nets");
        _lookup = _ => OpenOrder("nets");
        _captureStatus = HttpStatusCode.PaymentRequired;
        _captureAnswer = $$"""{"message":"No","code":"{{code}}","source":"internal"}""";

        ((await provider.CapturePaymentAsync(Request("nets"))).ErrorCode == PaymentCaptureErrorCodes.OutcomeUnknown).ShouldBe(isUnknown);
    }

    /// <summary>The request itself was accepted, and the answer says something else than "captured" or "refused".</summary>
    [Theory]
    [InlineData("stripe", """{"id":"pay_1","object":"payment_intent","status":"processing","currency":"eur","amount":10000}""")]
    [InlineData("paypal", """{"id":"cap_1","status":"PARTIALLY_REFUNDED","amount":{"currency_code":"EUR","value":"40.00"}}""")]
    [InlineData("quickpay", """{"id":1,"accepted":true,"currency":"EUR","operations":[{"id":2,"type":"capture","amount":4000,"qp_status_code":"50300"}]}""")]
    [InlineData("revolut", """{"id":"pay_1","state":"processing","amount":10000,"currency":"EUR"}""")]
    [InlineData("opayo", """{"instructionType":"release","status":"Error"}""")]
    [InlineData("buckaroo", """{"Key":"cap_1","Status":{"Code":{"Code":600}}}""")]
    public async Task AnAcceptedCaptureThatIsNotDoneYet_IsUnknown(string gateway, string answer)
    {
        var provider = await CreateAsync(gateway);
        _lookup = _ => OpenOrder(gateway);
        _captureAnswer = answer;

        (await provider.CapturePaymentAsync(Request(gateway))).ErrorCode.ShouldBe(PaymentCaptureErrorCodes.OutcomeUnknown);
    }

    [Fact]
    public async Task ACaptureThatFailedBetweenQuickpayAndTheBank_IsNotCalledNothing()
    {
        var provider = await CreateAsync("quickpay");
        _lookup = _ => """{"id":1,"accepted":true,"currency":"EUR","operations":[{"id":2,"type":"capture","amount":4000,"qp_status_code":"50300"}]}""";

        (await provider.GetCapturedAsync(Request("quickpay"))).IsKnown.ShouldBeFalse();
    }

    /// <summary>"Send one of them, not both": https://docs.kustom.co/order-management/idempotency-and-retries/</summary>
    [Fact]
    public async Task KustomGetsOneKeyHeader()
    {
        _keyHeader = "Klarna-Idempotency-Key";
        _lookup = _ => OpenOrder("kustom");
        var provider = await CreateAsync("kustom");

        await provider.CapturePaymentAsync(Request("kustom"));

        _requests.ShouldHaveSingleItem().Key.ShouldBeNull();
    }

    public static TheoryData<string> Gateways =>
        ["stripe", "paypal", "klarna", "kustom", "nets", "mollie", "quickpay", "revolut", "worldpay", "opayo", "buckaroo"];

    [Theory]
    [InlineData("stripe")]
    [InlineData("paypal")]
    [InlineData("klarna")]
    [InlineData("kustom")]
    [InlineData("nets")]
    [InlineData("mollie")]
    [InlineData("quickpay")]
    [InlineData("revolut")]
    [InlineData("buckaroo")]
    public async Task TheGatewayTellsWhatWasCaptured(string gateway)
    {
        var provider = await CreateAsync(gateway);

        _lookup = path => CapturedOrder(gateway, path);
        var captured = await provider.GetCapturedAsync(Request(gateway));
        captured.IsKnown.ShouldBeTrue();
        captured.AmountCaptured.ShouldBe(40m);
        captured.TransactionId.ShouldNotBeNullOrEmpty();

        _lookup = _ => gateway == "mollie" ? """{"_embedded":{"captures":[]}}""" : OpenOrder(gateway);
        var open = await provider.GetCapturedAsync(Request(gateway));
        open.IsKnown.ShouldBeTrue();
        open.AmountCaptured.ShouldBe(0m);
        _requests.ShouldNotContain(r => IsCapture(r.Method, r.Path), "looking up changes nothing");
    }

    [Theory]
    [InlineData("opayo")]
    [InlineData("worldpay")]
    public async Task AGatewayThatCannotTell_SaysSo(string gateway)
    {
        var provider = await CreateAsync(gateway);

        (await provider.GetCapturedAsync(Request(gateway))).IsKnown.ShouldBeFalse();
        provider.CaptureKeyLifetime.ShouldBeNull();
    }

    [Theory]
    [InlineData("klarna", "/release-remaining-authorization")]
    [InlineData("mollie", "/release-authorization")]
    public async Task TheRestIsReleasedWhereTheGatewayOffersThat(string gateway, string path)
    {
        var provider = await CreateAsync(gateway);

        (await provider.ReleaseRemainderAsync(Request(gateway))).ShouldBeTrue();

        _requests.ShouldHaveSingleItem().Path.ShouldEndWith(path);
    }

    [Fact]
    public async Task NetsReleasesTheRestWithTheCaptureItself()
    {
        var provider = await CreateAsync("nets");
        _lookup = _ => OpenOrder("nets");

        await provider.CapturePaymentAsync(Request("nets"));

        using var body = JsonDocument.Parse(_requests.Last(r => r.Method == HttpMethod.Post).Body!);
        body.RootElement.GetProperty("finalCharge").GetBoolean().ShouldBeTrue();
    }

    private string _keyHeader = "Idempotency-Key";

    private static bool IsCapture(HttpMethod method, string path) =>
        method != HttpMethod.Get && !path.EndsWith("/token", StringComparison.Ordinal);

    private static string OpenOrder(string gateway) => gateway switch
    {
        "stripe" => """{"id":"pay_1","object":"payment_intent","status":"requires_capture","currency":"eur","amount":10000,"amount_received":0,"amount_capturable":10000}""",
        "paypal" => """{"id":"pay_1","status":"CREATED","amount":{"currency_code":"EUR","value":"100.00"}}""",
        "klarna" or "kustom" => """{"order_id":"pay_1","status":"AUTHORIZED","purchase_currency":"EUR","order_amount":10000,"captured_amount":0,"remaining_authorized_amount":10000}""",
        "nets" => """{"payment":{"paymentId":"pay_1","summary":{"reservedAmount":10000},"orderDetails":{"amount":10000,"currency":"EUR"}}}""",
        "mollie" => """{"id":"pay_1","status":"authorized","amount":{"value":"100.00","currency":"EUR"}}""",
        "quickpay" => """{"id":1,"accepted":true,"state":"pending","currency":"EUR","operations":[{"id":1,"type":"authorize","amount":10000,"qp_status_code":"20000"}]}""",
        "revolut" => """{"id":"pay_1","state":"authorised","amount":10000,"currency":"EUR"}""",
        "buckaroo" => """{"Key":"pay_1","Status":{"Code":{"Code":190}},"Currency":"EUR","AmountDebit":100.00,"Invoice":"INV-1","ServiceCode":"visa","RelatedTransactions":[]}""",
        "opayo" => """{"transactionId":"pay_1","status":"Ok","currency":"EUR","amount":{"totalAmount":10000}}""",
        _ => "{}"
    };

    private static string CapturedOrder(string gateway, string path) => gateway switch
    {
        "stripe" => """{"id":"pay_1","object":"payment_intent","status":"succeeded","currency":"eur","amount":10000,"amount_received":4000}""",
        "paypal" => path.Contains("/orders/", StringComparison.Ordinal)
            ? """{"id":"order_1","status":"COMPLETED","purchase_units":[{"payments":{"captures":[{"id":"cap_1","status":"COMPLETED","amount":{"currency_code":"EUR","value":"40.00"}}]}}]}"""
            : """{"id":"pay_1","status":"CAPTURED","amount":{"currency_code":"EUR","value":"100.00"},"supplementary_data":{"related_ids":{"order_id":"order_1"}}}""",
        "klarna" or "kustom" => """{"order_id":"pay_1","status":"CAPTURED","purchase_currency":"EUR","order_amount":10000,"captured_amount":4000,"remaining_authorized_amount":6000}""",
        "nets" => """{"payment":{"paymentId":"pay_1","summary":{"reservedAmount":10000,"chargedAmount":4000},"orderDetails":{"amount":10000,"currency":"EUR"}}}""",
        "mollie" => """
            {"_embedded":{"captures":[
              {"id":"cpt_0","status":"failed","amount":{"value":"40.00","currency":"EUR"}},
              {"id":"cpt_1","status":"succeeded","amount":{"value":"40.00","currency":"EUR"}}]}}
            """,
        "quickpay" => """
            {"id":1,"accepted":true,"state":"processed","currency":"EUR","operations":[
              {"id":1,"type":"authorize","amount":10000,"qp_status_code":"20000"},
              {"id":2,"type":"capture","amount":4000,"qp_status_code":"40000"},
              {"id":3,"type":"capture","amount":4000,"qp_status_code":"20000"}]}
            """,
        "revolut" => """{"id":"pay_1","state":"completed","amount":10000,"currency":"EUR","payments":[{"id":"p1","state":"captured","captured_amount":4000}]}""",
        "buckaroo" => path.EndsWith("/cap_1", StringComparison.Ordinal)
            ? """{"Key":"cap_1","Status":{"Code":{"Code":190}},"Currency":"EUR","AmountDebit":40.00}"""
            : """{"Key":"pay_1","Status":{"Code":{"Code":190}},"Currency":"EUR","AmountDebit":100.00,"RelatedTransactions":[{"RelationType":"capture","RelatedTransactionKey":"cap_1"}]}""",
        _ => "{}"
    };

    private async Task<IPaymentCaptureProvider> CreateAsync(string gateway)
    {
        var handler = new StubHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"tok","token_type":"Bearer","expires_in":3600}""");
            }

            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
            _requests.Add((request.Method, path, body, request.Headers.TryGetValues(_keyHeader, out var keys) ? keys.Single() : null));
            if (request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, _lookup(path));
            }

            return _failure != null ? throw _failure : Json(_captureStatus, _captureAnswer);
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        PaymentProviderBase provider = gateway switch
        {
            "stripe" => new StripePaymentProvider(_currencies, NullLogger<StripePaymentProvider>.Instance, factory.Object),
            "paypal" => new PayPalPaymentProvider(factory.Object, _currencies, NullLogger<PayPalPaymentProvider>.Instance),
            "klarna" => new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, _currencies, factory.Object),
            "kustom" => new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, _currencies, factory.Object),
            "nets" => new NetsEasyPaymentProvider(NullLogger<NetsEasyPaymentProvider>.Instance, _currencies, factory.Object),
            "mollie" => new MolliePaymentProvider(NullLogger<MolliePaymentProvider>.Instance, _currencies, factory.Object),
            "quickpay" => new QuickpayPaymentProvider(NullLogger<QuickpayPaymentProvider>.Instance, _currencies, factory.Object),
            "revolut" => new RevolutPaymentProvider(NullLogger<RevolutPaymentProvider>.Instance, _currencies, factory.Object),
            "worldpay" => new WorldPayPaymentProvider(NullLogger<WorldPayPaymentProvider>.Instance, _currencies, factory.Object),
            "opayo" => new OpayoPaymentProvider(NullLogger<OpayoPaymentProvider>.Instance, _currencies, factory.Object) { LookupRetryDelay = TimeSpan.Zero },
            _ => new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, _currencies, factory.Object)
        };
        await provider.ConfigureAsync(new PaymentProviderConfiguration(Settings(gateway), isTestMode: true));
        if (provider is PayPalPaymentProvider payPal)
        {
            payPal.SetClientForTesting(new PaypalServerSdkClient.Builder()
                .ClientCredentialsAuth(new ClientCredentialsAuthModel.Builder("id", "secret").Build())
                .HttpClientConfig(c => c.HttpClientInstance(new HttpClient(handler, disposeHandler: false), overrideHttpClientConfiguration: false).NumberOfRetries(0))
                .Build());
        }

        return (IPaymentCaptureProvider)provider;
    }

    private static Dictionary<string, string> Settings(string gateway) => gateway switch
    {
        "stripe" => new() { ["secretKey"] = "sk_test_fake", ["publishableKey"] = "pk_test_fake", ["webhookSecret"] = "whsec_fake" },
        "paypal" => new() { ["clientId"] = "id", ["clientSecret"] = "secret", ["webhookId"] = "WH-1", ["captureMode"] = "manual" },
        "klarna" => new() { ["username"] = "user", ["password"] = "pass", ["region"] = "EU", ["webhookSecret"] = "secret" },
        "kustom" => new() { ["username"] = "user", ["password"] = "pass" },
        "nets" => new() { ["secretKey"] = "secret", ["webhookSecret"] = "NetsWebhookSecret1234" },
        "mollie" => new() { ["apiKey"] = "test_abcdefghijklmnopqrstuvwxyz1234" },
        "quickpay" => new() { ["apiKey"] = "key", ["privateKey"] = "private" },
        "revolut" => new() { ["secretKey"] = "sk_sandbox_test_key", ["webhookSigningSecret"] = "wsk_test", ["captureMode"] = "manual", ["apiVersion"] = "2026-10-06" },
        "worldpay" => new() { ["serviceKey"] = "svc", ["clientKey"] = "cli", ["merchantEntity"] = "default", ["merchantId"] = "checkout-id", ["webhookSecret"] = "hmac" },
        "opayo" => new() { ["vendorName"] = "vendor", ["integrationKey"] = "key", ["integrationPassword"] = "pass" },
        _ => new() { ["websiteKey"] = "WEBKEY", ["secretKey"] = "SECRET" }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
