using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.DHL;
using Merchello.Core.Shipping.Providers.EasyPost;
using Merchello.Core.Shipping.Providers.FedEx;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Providers.Shipmondo;
using Merchello.Core.Shipping.Providers.UPS;
using Merchello.Core.Warehouses.Models;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Providers;

/// <summary>
/// The carriers say themselves whether they are down or only refuse one address.
/// </summary>
public class CarrierOutageSignalTests
{
    private const string Token = """{"access_token":"token","expires_in":"3600"}""";

    /// <summary>Error bodies that the carriers' clients can read. They take another path than a body that is no JSON.</summary>
    private static readonly Dictionary<string, string> ReadableErrors = new()
    {
        ["dhl"] = """{"title":"Error","detail":"Something about the request"}""",
        ["easypost"] = """{"error":{"code":"E","message":"Something about the request"}}""",
        ["fedex"] = """{"errors":[{"code":"E","message":"Something about the request"}]}""",
        ["shipmondo"] = """{"error":"Something about the request"}""",
        ["ups"] = """{"response":{"errors":[{"code":"E","message":"Something about the request"}]}}"""
    };

    public static TheoryData<string, HttpStatusCode, bool, CarrierOutageKind?> Answers()
    {
        var data = new TheoryData<string, HttpStatusCode, bool, CarrierOutageKind?>();
        foreach (var carrier in ReadableErrors.Keys)
        {
            foreach (var isReadable in new[] { true, false })
            {
                data.Add(carrier, HttpStatusCode.BadRequest, isReadable, null);
                data.Add(carrier, HttpStatusCode.TooManyRequests, isReadable, CarrierOutageKind.RateLimited);
                data.Add(carrier, HttpStatusCode.ServiceUnavailable, isReadable, CarrierOutageKind.Unavailable);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task CarrierAnswersWithAnError_OnlyItsOwnProblemsAreAnOutage(
        string carrier, HttpStatusCode statusCode, bool isReadable, CarrierOutageKind? expected)
    {
        var quote = await AskAsync(carrier, request => IsTokenRequest(request)
            ? Answer(HttpStatusCode.OK, carrier == "fedex" ? Token.Replace("\"3600\"", "3600") : Token)
            : Answer(statusCode, isReadable ? ReadableErrors[carrier] : "<html>error</html>"));

        quote.Errors.ShouldNotBeEmpty();
        quote.Outage.ShouldBe(expected);
    }

    [Theory]
    [InlineData("fedex", HttpStatusCode.Unauthorized, null)]
    [InlineData("fedex", HttpStatusCode.BadGateway, CarrierOutageKind.Unavailable)]
    [InlineData("ups", HttpStatusCode.Unauthorized, null)]
    [InlineData("ups", HttpStatusCode.BadGateway, CarrierOutageKind.Unavailable)]
    public async Task CarrierRefusesToSignIn_IsOnlyAnOutageForAServerError(
        string carrier, HttpStatusCode statusCode, CarrierOutageKind? expected)
    {
        var quote = await AskAsync(carrier, _ => Answer(statusCode, "no"));

        quote.Errors.ShouldNotBeEmpty();
        quote.Outage.ShouldBe(expected);
    }

    [Theory]
    [InlineData("dhl")]
    [InlineData("easypost")]
    [InlineData("fedex")]
    [InlineData("shipmondo")]
    [InlineData("ups")]
    public async Task CarrierCannotBeReached_IsAnOutage(string carrier)
    {
        (await AskAsync(carrier, _ => throw new HttpRequestException("connection refused"))).Outage
            .ShouldBe(CarrierOutageKind.Unavailable);
        (await AskAsync(carrier, _ => throw new TaskCanceledException())).Outage
            .ShouldBe(CarrierOutageKind.TimedOut);
    }

    private static bool IsTokenRequest(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal);

    private static HttpResponseMessage Answer(HttpStatusCode statusCode, string body) =>
        new(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<ShippingRateQuote> AskAsync(string carrier, Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        using var client = new HttpClient(new AnsweringHandler(answer));
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);
        var settings = Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" });
        var rates = Mock.Of<IExchangeRateCache>();
        var currency = Mock.Of<ICurrencyService>();
        IShippingProvider provider = carrier switch
        {
            "dhl" => new DhlShippingProvider(settings, rates, currency, clients.Object),
            "easypost" => new EasyPostShippingProvider(settings, rates, currency, clients.Object),
            "fedex" => new FedExShippingProvider(settings, rates, currency, clients.Object),
            "shipmondo" => new ShipmondoShippingProvider(settings, rates, currency, clients.Object),
            _ => new UpsShippingProvider(settings, rates, currency, clients.Object)
        };

        // The sign-in tokens are kept per client id.
        var unique = Guid.NewGuid().ToString("N");
        await provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = carrier,
            IsEnabled = true,
            SettingsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["apiKey"] = "key",
                ["apiSecret"] = "secret",
                ["apiUser"] = "user",
                ["clientId"] = unique,
                ["clientSecret"] = unique,
                ["accountNumber"] = "123456789",
                ["environment"] = "sandbox"
            })
        });

        var address = new Address
        {
            Name = "Somebody",
            AddressOne = "1 High Street",
            TownCity = "New York",
            CountyState = new CountyState { RegionCode = "NY" },
            PostalCode = "10001",
            CountryCode = "US"
        };
        var quote = await provider.GetRatesForAllServicesAsync(
            new ShippingQuoteRequest
            {
                CountryCode = "US",
                RegionCode = "NY",
                PostalCode = "10001",
                City = "New York",
                CurrencyCode = "USD",
                OriginAddress = address,
                DestinationAddress = address,
                Packages = [new ShipmentPackage(1m, 25m, 20m, 10m)]
            },
            new WarehouseProviderConfig { WarehouseId = Guid.NewGuid(), ProviderKey = carrier, IsEnabled = true });
        return quote.ShouldNotBeNull();
    }

    private sealed class AnsweringHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
