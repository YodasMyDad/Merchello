using System.Net;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Core.Payments.Providers.Quickpay;
using Merchello.Core.Payments.Providers.Revolut;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Payments.Providers.TrueLayer;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// The shopper is back from the gateway, and the payment there does not say which order it is for. That is not the same as
/// the payment of another order: the money may be taken for this one.
/// </summary>
public class MissingOrderReferenceTests
{
    private static readonly Guid InvoiceId = Guid.Parse("5b1f3c0e-6a1d-4a53-9d0b-0f6f0c7f2a11");

    // Provider, session ID, answer with REF and STATE, state of a paid payment, state of a dead payment
    private static readonly Dictionary<string, (string SessionId, string Answer, string Paid, string Dead)> Gateways = new()
    {
        ["klarna"] = ("ord-1", """{"order_id":"ord-1","status":STATE,"fraud_status":"ACCEPTED","merchant_reference1":REF,"purchase_currency":"EUR","order_amount":10000,"captured_amount":0}""", "\"AUTHORIZED\"", "\"CANCELLED\""),
        ["kustom"] = ("ord-1", """{"order_id":"ord-1","status":STATE,"fraud_status":"ACCEPTED","merchant_reference1":REF,"purchase_currency":"EUR","order_amount":10000,"captured_amount":0}""", "\"AUTHORIZED\"", "\"CANCELLED\""),
        ["nets-easy"] = ("nets-1", """{"payment":{"paymentId":"nets-1","orderDetails":{"amount":10000,"currency":"EUR","reference":REF},"summary":STATE}}""", """{"reservedAmount":10000,"chargedAmount":10000}""", """{"reservedAmount":10000,"cancelledAmount":10000}"""),
        ["buckaroo"] = ("TX_1", """{"Key":"TX_1","Invoice":REF,"ServiceCode":"visa","Currency":"EUR","AmountDebit":100.00,"MutationType":1,"AdditionalParameters":null,"Status":{"Code":{"Code":STATE}}}""", "190", "490"),
        ["mollie"] = ("tr_1", """{"id":"tr_1","status":STATE,"amount":{"currency":"EUR","value":"100.00"},"metadata":{"invoiceId":REF}}""", "\"paid\"", "\"canceled\""),
        ["quickpay"] = ("99685196", """{"id":99685196,"accepted":true,"state":STATE,"currency":"EUR","balance":10000,"variables":{"invoice_id":REF},"operations":[{"id":1,"type":"authorize","amount":10000,"pending":false,"qp_status_code":"20000"},{"id":2,"type":"capture","amount":10000,"pending":false,"qp_status_code":"20000"}]}""", "\"processed\"", "\"cancelled\""),
        ["revolut"] = ("rev-1", """{"id":"rev-1","state":STATE,"amount":10000,"currency":"EUR","merchant_order_ext_ref":REF}""", "\"completed\"", "\"cancelled\""),
        ["truelayer"] = ("tl-1", """{"id":"tl-1","amount_in_minor":10000,"currency":"EUR","status":STATE,"metadata":{"invoiceId":REF}}""", "\"settled\"", "\"failed\""),
        ["stripe"] = ("pi_1", """{"id":"pi_1","object":"payment_intent","status":STATE,"amount":10000,"amount_received":10000,"currency":"eur","metadata":{"invoiceId":REF}}""", "\"succeeded\"", "\"canceled\""),
        ["stripe-page"] = ("cs_1", """{"id":"cs_1","object":"checkout.session","status":STATE,"payment_status":"unpaid","payment_intent":"cs_1","amount_total":10000,"currency":"eur","metadata":{"invoiceId":REF}}""", "\"complete\"", "\"expired\"")
    };

    public static TheoryData<string> GatewayNames => new(Gateways.Keys);

    [Theory]
    [MemberData(nameof(GatewayNames))]
    public async Task MissingReference_OfAPaidPayment_IsUnclear(string gateway)
    {
        foreach (var missing in new[] { "null", "\"\"" })
        {
            var result = await AskAsync(gateway, missing, Gateways[gateway].Paid);

            result.Success.ShouldBeFalse("nothing proves that this order was paid");
            result.IsTransientFailure.ShouldBeTrue(result.ErrorMessage);
            result.ErrorCode.ShouldBe("invoice_mismatch");
            result.TransactionId.ShouldBe(Gateways[gateway].SessionId, "staff need it to find the payment");
        }
    }

    [Theory]
    [MemberData(nameof(GatewayNames))]
    public async Task MissingReference_OfADeadPayment_IsAFailure(string gateway)
    {
        var result = await AskAsync(gateway, "null", Gateways[gateway].Dead);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse(result.ErrorMessage);
    }

    [Theory]
    [MemberData(nameof(GatewayNames))]
    public async Task AnotherReference_IsAFailure(string gateway)
    {
        var result = await AskAsync(gateway, $"\"{Guid.NewGuid():N}\"", Gateways[gateway].Paid);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse(result.ErrorMessage);
        result.ErrorCode.ShouldBe("invoice_mismatch");
    }

    [Theory]
    [MemberData(nameof(GatewayNames))]
    public async Task OwnReference_IsNotAMismatch(string gateway)
    {
        var result = await AskAsync(gateway, $"\"{InvoiceId:N}\"", Gateways[gateway].Paid);

        result.ErrorCode.ShouldNotBe("invoice_mismatch");
        if (gateway != "stripe-page") // It goes on to look up the payment, which this stand-in does not have
        {
            result.Success.ShouldBeTrue(result.ErrorMessage);
        }
    }

    private static async Task<PaymentResult> AskAsync(string gateway, string reference, string state)
    {
        var (sessionId, answer, _, _) = Gateways[gateway];
        var json = answer.Replace("REF", reference).Replace("STATE", state);
        var http = new Clients(new Handler(json));
        var currencies = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" }));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        IPaymentProvider provider = gateway switch
        {
            "klarna" => new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, currencies, http),
            "kustom" => new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, currencies, http),
            "nets-easy" => new NetsEasyPaymentProvider(NullLogger<NetsEasyPaymentProvider>.Instance, currencies, http),
            "buckaroo" => new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, currencies, http),
            "mollie" => new MolliePaymentProvider(NullLogger<MolliePaymentProvider>.Instance, currencies, http),
            "quickpay" => new QuickpayPaymentProvider(NullLogger<QuickpayPaymentProvider>.Instance, currencies, http),
            "revolut" => new RevolutPaymentProvider(NullLogger<RevolutPaymentProvider>.Instance, currencies, http),
            "truelayer" => new TrueLayerPaymentProvider(NullLogger<TrueLayerPaymentProvider>.Instance, currencies, http),
            _ => new StripePaymentProvider(currencies, NullLogger<StripePaymentProvider>.Instance, http)
        };
        await provider.ConfigureAsync(new PaymentProviderConfiguration(
            new Dictionary<string, string>
            {
                ["username"] = "user",
                ["password"] = "pass",
                ["region"] = "EU",
                ["secretKey"] = gateway.StartsWith("stripe", StringComparison.Ordinal) ? "sk_test_fake" : "secret",
                ["publishableKey"] = "pk_test_fake",
                ["webhookSecret"] = "whsec_fake_1234567",
                ["websiteKey"] = "website",
                ["apiKey"] = gateway == "mollie" ? "test_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM" : "api",
                ["captureMode"] = "automatic",
                ["clientId"] = "client",
                ["clientSecret"] = "secret",
                ["signingKeyId"] = "kid",
                ["privateKey"] = key.ExportPkcs8PrivateKeyPem(),
                ["merchantAccountId"] = "11111111-2222-3333-4444-555555555555",
                ["accountHolderName"] = "Shop",
                ["settlementTrigger"] = "settled"
            },
            isTestMode: true));
        try
        {
            return await provider.ProcessPaymentAsync(new ProcessPaymentRequest
            {
                InvoiceId = InvoiceId,
                ProviderAlias = gateway,
                SessionId = sessionId,
                Amount = 100m,
                CurrencyCode = "EUR"
            });
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Handler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.RequestUri!.AbsolutePath == "/connect/token" ? """{"access_token":"tok","expires_in":3600}""" : json,
                    Encoding.UTF8,
                    "application/json")
            });
    }
}
