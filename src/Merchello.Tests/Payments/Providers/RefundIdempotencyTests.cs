using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.Pay.API.WebStore.Interfaces;
using Amazon.Pay.API.WebStore.Refund;
using Merchello.Core;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.AmazonPay;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PaypalServerSdk.Standard;
using PaypalServerSdk.Standard.Authentication;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// A provider may only say that a repeated refund is safe when its refund request carries the key. Whether the gateway
/// honours the key is a matter of its documentation, which no test can check.
/// </summary>
public class RefundIdempotencyTests
{
    private const string Key = "return-refund-key";

    private readonly RecordingHandler _http = new();
    private readonly Mock<IWebStoreClient> _amazon = new();
    private readonly Mock<IGiftCardService> _giftCards = new();
    private readonly List<string> _refunds = [];

    public RefundIdempotencyTests()
    {
        _amazon
            .Setup(c => c.CreateRefund(It.IsAny<CreateRefundRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<CreateRefundRequest, Dictionary<string, string>>((_, headers) => _refunds.Add(string.Join("\n", headers)))
            .Returns(new RefundResponse());
        _giftCards
            .Setup(s => s.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RefundToGiftCardParameters, CancellationToken>((p, _) => _refunds.Add(p.TransactionReference ?? string.Empty))
            .ReturnsAsync(new CrudResult<GiftCard> { ResultObject = new GiftCard() });
    }

    public static TheoryData<string> ProvidersThatClaimIt() =>
        [.. ProviderTypes().Select(t => new RefundIdempotencyTests().Create(t).Metadata).Where(m => m.SupportsRefundIdempotency).Select(m => m.Alias)];

    [Theory]
    [MemberData(nameof(ProvidersThatClaimIt))]
    public async Task ProviderThatClaimsRefundIdempotency_SendsTheKeyWithTheRefund(string alias)
    {
        var provider = ProviderTypes().Select(Create).Single(p => p.Metadata.Alias == alias);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(CreateConfiguration(alias), isTestMode: true));
        Connect(provider);

        await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = alias == Constants.PaymentProviders.Aliases.GiftCard ? $"gc:{Guid.NewGuid():N}:{Guid.NewGuid():N}" : "pi_1",
            Amount = 10m,
            CurrencyCode = "GBP",
            OriginalAmount = 25m,
            Reason = "Return",
            IdempotencyKey = Key
        });

        // Amazon Pay allows 32 characters, so its key is a hash
        var expected = alias == "amazonpay" ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))[..32] : Key;
        var sent = _refunds.Concat(_http.Refunds).ToList();
        sent.ShouldNotBeEmpty("No refund request was captured. A provider that is new here needs its own configuration below.");
        sent.ShouldAllBe(request => request.Contains(expected));
    }

    /// <summary>
    /// Only a clear refusal lets staff refund again. Everything else can be a refund that was made.
    /// </summary>
    [Theory]
    [MemberData(nameof(FailedAnswers))]
    public async Task OnlyAClearRefusal_IsReportedAsRefused(string alias, string answer, bool isRefused)
    {
        var provider = ProviderTypes().Select(Create).Single(p => p.Metadata.Alias == alias);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(CreateConfiguration(alias), isTestMode: true));
        Connect(provider);
        _http.RefundAnswer = () => answer switch
        {
            "timeout" => throw new TaskCanceledException("The gateway did not answer in time."),
            "not connected" => throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made."),
            "closed" => throw new HttpRequestException(HttpRequestError.ResponseEnded, "The connection was closed."),
            _ => RecordingHandler.Json("""{"message":"no"}""", (HttpStatusCode)int.Parse(answer))
        };

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = alias == "shoppay" ? "receipt_1" : "1001", // Quickpay needs a number, which Shop Pay takes for an order
            Amount = 10m,
            CurrencyCode = "GBP",
            OriginalAmount = 25m,
            Reason = "Return",
            IdempotencyKey = Key
        });

        _http.Refunds.ShouldNotBeEmpty("The refund request was not captured.");
        result.Success.ShouldBeFalse();
        result.IsRefused.ShouldBe(isRefused, result.ErrorMessage);
    }

    /// <summary>
    /// PayPal names 38 characters as the limit of a request ID on one page and 10,000 on another. The later refunds of a
    /// return have to differ within 38. All other keys stay as released versions sent them: a refund that waits to be
    /// repeated would be paid again under another ID.
    /// </summary>
    [Fact]
    public async Task PayPal_SendsShortRequestIdsForTheLaterRefundsOfAReturn_AndLeavesTheOthersAlone()
    {
        var first = $"return-refund-{Guid.NewGuid():N}";
        var orderPage = $"refund-{Guid.NewGuid():N}-{Guid.NewGuid():N}";

        var ids = new List<string>();
        foreach (var key in new[] { first, orderPage, $"{first}-2", $"{first}-3", $"{first}-2" })
        {
            ids.Add(await GetPayPalRequestIdAsync(key));
        }

        ids[0].ShouldBe(first);
        ids[1].ShouldBe(orderPage);
        ids[2].Length.ShouldBe(36);
        ids[3].Length.ShouldBe(36);
        ids[3].ShouldNotBe(ids[2]);
        ids[4].ShouldBe(ids[2]);
    }

    public static TheoryData<string, string, bool> FailedAnswers()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var alias in new[] { "klarna", "kustom", "mollie", "truelayer", "paypal", "shoppay", "revolut", "quickpay", "nets-easy" })
        {
            data.Add(alias, "400", true);
            data.Add(alias, "409", false);
            data.Add(alias, "500", false);
            data.Add(alias, "timeout", false);
            data.Add(alias, "closed", false);
            data.Add(alias, "not connected", true);
        }

        return data;
    }

    private async Task<string> GetPayPalRequestIdAsync(string key)
    {
        var alias = Constants.PaymentProviders.Aliases.PayPal;
        var provider = ProviderTypes().Select(Create).Single(p => p.Metadata.Alias == alias);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(CreateConfiguration(alias), isTestMode: true));
        Connect(provider);
        await provider.RefundPaymentAsync(new RefundRequest { PaymentId = Guid.NewGuid(), TransactionId = "capture_1", Amount = 10m, CurrencyCode = "GBP", IdempotencyKey = key });
        return _http.Refunds[^1].Split('\n').Single(line => line.StartsWith("PayPal-Request-Id:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim();
    }

    private static IEnumerable<Type> ProviderTypes() =>
        typeof(IPaymentProvider).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IPaymentProvider).IsAssignableFrom(t) && t != typeof(RegisteredPaymentProvider));

    private IPaymentProvider Create(Type type)
    {
        var constructor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).ThenBy(c => c.GetParameters().Count(p => p.ParameterType.Name == "IInvoiceService")).Last();
        return (IPaymentProvider)constructor.Invoke([.. constructor.GetParameters().Select(p => CreateArgument(p.ParameterType))]);
    }

    private object CreateArgument(Type type)
    {
        if (type == typeof(ICurrencyService))
        {
            return new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));
        }

        if (type == typeof(IHttpClientFactory))
        {
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_http, disposeHandler: false));
            return factory.Object;
        }

        if (type == typeof(IGiftCardService))
        {
            return _giftCards.Object;
        }

        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ILogger<>)
            ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(type.GenericTypeArguments))!
            : ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(type))!).Object;
    }

    /// <summary>These two use an SDK that does not take its connection from the client factory.</summary>
    private void Connect(IPaymentProvider provider)
    {
        switch (provider)
        {
            case AmazonPayPaymentProvider amazon:
                amazon.WebStoreClientFactory = _ => _amazon.Object;
                break;
            case PayPalPaymentProvider payPal:
                payPal.SetClientForTesting(new PaypalServerSdkClient.Builder()
                    .ClientCredentialsAuth(new ClientCredentialsAuthModel.Builder("id", "secret").Build())
                    .HttpClientConfig(c => c.HttpClientInstance(new HttpClient(_http, disposeHandler: false), overrideHttpClientConfiguration: false))
                    .Build());
                break;
        }
    }

    /// <summary>What the providers need before they send anything. Nothing here is real.</summary>
    private static Dictionary<string, string> CreateConfiguration(string alias)
    {
        using var rsa = RSA.Create(2048);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        return new Dictionary<string, string>
        {
            ["secretKey"] = "sk_test_1",
            ["publishableKey"] = "pk_test_1",
            ["apiKey"] = "test_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM",
            ["clientId"] = "client-1",
            ["clientSecret"] = "secret-1",
            ["username"] = "user-1",
            ["password"] = "password-1",
            ["publicKeyId"] = "SANDBOX-KEY",
            ["storeId"] = "amzn1.application-oa2-client.store",
            ["region"] = "EU",
            ["shopDomain"] = "demo-store.myshopify.com",
            ["shopId"] = "12345678",
            ["storefrontAccessToken"] = "sf_1",
            ["adminAccessToken"] = "shpat_1",
            ["signingKeyId"] = "kid-1",
            ["merchantAccountId"] = "11111111-2222-3333-4444-555555555555",
            ["privateKey"] = alias == Constants.PaymentProviders.Aliases.TrueLayer ? ecdsa.ExportPkcs8PrivateKeyPem() : rsa.ExportPkcs8PrivateKeyPem()
        };
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Refunds { get; } = [];

        public Func<HttpResponseMessage>? RefundAnswer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.Method == HttpMethod.Post && (path.Contains("refund") || body.Contains("refundCreate")))
            {
                Refunds.Add($"{request.Headers}\n{body}");
                return RefundAnswer?.Invoke() ?? Json("{}");
            }

            return Json(body.Contains("shopPayPaymentRequestReceipt")
                ? """
                  {"data":{"shopPayPaymentRequestReceipt":{"order":{"id":"gid://shopify/Order/1","currencyCode":"GBP","transactions":[
                  {"id":"gid://shopify/OrderTransaction/1","kind":"CAPTURE","status":"SUCCESS","gateway":"shopify_payments",
                  "amountSet":{"presentmentMoney":{"amount":"25.00","currencyCode":"GBP"}}}]}}}}
                  """
                : """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
        }

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
