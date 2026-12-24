using System.Net;
using System.Text;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Payments.Providers.Quickpay;
using Merchello.Core.Payments.Providers.Revolut;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// A provider says that a payment link is closed only when nobody can pay with it any more.
/// </summary>
public class GatewayLinkClosingTests
{
    private readonly List<string> _requests = [];
    private readonly CurrencyService _currencies = new(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" }));

    [Theory]
    [InlineData("paypal", """{"id":"link_1","status":"PAID"}""", true)]
    [InlineData("paypal", """{"id":"link_1","status":"SENT"}""", false)]
    [InlineData("paypal", """{"id":"link_1","status":"PARTIALLY_PAID"}""", false)]
    [InlineData("quickpay", """{"id":1,"accepted":true,"state":"processed","currency":"EUR"}""", true)]
    [InlineData("quickpay", """{"id":1,"accepted":false,"state":"initial","currency":"EUR"}""", false)]
    [InlineData("revolut", """{"id":"link_1","state":"completed"}""", true)]
    [InlineData("revolut", """{"id":"link_1","state":"cancelled"}""", true)]
    [InlineData("revolut", """{"id":"link_1","state":"pending"}""", false)]
    [InlineData("revolut", """{"id":"link_1","state":"processing"}""", false)]
    public async Task WhenClosingIsRefused_TheStateDecides(string gateway, string state, bool isClosed)
    {
        var provider = await CreateAsync(gateway, request => request.Method == HttpMethod.Get
            ? (HttpStatusCode.OK, state)
            : (HttpStatusCode.UnprocessableEntity, """{"message":"Not possible."}"""));

        (await provider.DeactivatePaymentLinkAsync("link_1")).ShouldBe(isClosed);
    }

    [Fact]
    public async Task Stripe_ClosesThePagesThatCustomersHaveOpen()
    {
        var provider = await CreateAsync("stripe", request => request.Method == HttpMethod.Get
            ? (HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[{"id":"cs_1","object":"checkout.session","status":"open"},{"id":"cs_2","object":"checkout.session","status":"open"}]}""")
            : (HttpStatusCode.OK, """{"id":"x"}"""));

        (await provider.DeactivatePaymentLinkAsync("plink_1")).ShouldBeTrue();

        _requests[0].ShouldBe("POST /v1/payment_links/plink_1");
        _requests[1].ShouldContain("payment_link=plink_1");
        _requests[1].ShouldContain("status=open");
        _requests.Skip(2).ShouldBe(["POST /v1/checkout/sessions/cs_1/expire", "POST /v1/checkout/sessions/cs_2/expire"]);
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("expired", true)]
    [InlineData("open", false)]
    public async Task Stripe_APageThatCannotBeClosed_IsLookedUp(string status, bool isClosed)
    {
        var provider = await CreateAsync("stripe", request => request switch
        {
            { Method: var method } when method != HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/expire", StringComparison.Ordinal) =>
                (HttpStatusCode.BadRequest, """{"error":{"type":"invalid_request_error","message":"Not open."}}"""),
            { Method: var method } when method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/cs_1", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, $$"""{"id":"cs_1","object":"checkout.session","status":"{{status}}"}"""),
            { Method: var method } when method == HttpMethod.Get =>
                (HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[{"id":"cs_1","object":"checkout.session","status":"open"}]}"""),
            _ => (HttpStatusCode.OK, """{"id":"plink_1"}""")
        });

        (await provider.DeactivatePaymentLinkAsync("plink_1")).ShouldBe(isClosed);
    }

    private async Task<PaymentProviderBase> CreateAsync(string gateway, Func<HttpRequestMessage, (HttpStatusCode Status, string Json)> respond)
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                return (HttpStatusCode.OK, """{"access_token":"tok","token_type":"Bearer","expires_in":3600}""");
            }

            _requests.Add($"{request.Method} {request.RequestUri.PathAndQuery}");
            return respond(request);
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        (PaymentProviderBase provider, Dictionary<string, string> settings) = gateway switch
        {
            "stripe" => ((PaymentProviderBase)new StripePaymentProvider(_currencies, NullLogger<StripePaymentProvider>.Instance, factory.Object),
                new Dictionary<string, string> { ["secretKey"] = "sk_test_fake", ["publishableKey"] = "pk_test_fake", ["webhookSecret"] = "whsec_fake" }),
            "paypal" => (new PayPalPaymentProvider(factory.Object, _currencies, NullLogger<PayPalPaymentProvider>.Instance),
                new() { ["clientId"] = "id", ["clientSecret"] = "secret", ["webhookId"] = "WH-1" }),
            "quickpay" => (new QuickpayPaymentProvider(NullLogger<QuickpayPaymentProvider>.Instance, _currencies, factory.Object),
                new() { ["apiKey"] = "key", ["privateKey"] = "private" }),
            _ => (new RevolutPaymentProvider(NullLogger<RevolutPaymentProvider>.Instance, _currencies, factory.Object),
                new() { ["secretKey"] = "sk_sandbox_test_key", ["webhookSigningSecret"] = "wsk_test", ["apiVersion"] = "2026-10-06" })
        };
        await provider.ConfigureAsync(new PaymentProviderConfiguration(settings, isTestMode: true));
        return provider;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, (HttpStatusCode Status, string Json)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, json) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
