using System.Net;
using System.Text;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ExchangeRates.Providers;

public class FrankfurterExchangeRateProviderTests
{
    private readonly List<string> _requests = [];

    [Fact]
    public async Task GetConfigurationFieldsAsync_BaseUrlIsOptional()
    {
        var field = (await CreateProvider().GetConfigurationFieldsAsync()).ShouldHaveSingleItem();

        field.Key.ShouldBe("baseUrl");
        field.FieldType.ShouldBe(ConfigurationFieldType.Url);
        field.IsRequired.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, "https://api.frankfurter.dev/v1")]
    [InlineData("  ", "https://api.frankfurter.dev/v1")]
    [InlineData("not a url", "https://api.frankfurter.dev/v1")]
    [InlineData("ftp://rates.example.com", "https://api.frankfurter.dev/v1")]
    [InlineData("http://frankfurter:8080/v1/", "http://frankfurter:8080/v1")]
    [InlineData("https://rates.example.com/frankfurter", "https://rates.example.com/frankfurter")]
    public async Task ConfigureAsync_SelectsHostForBothRequests(string? configured, string expected)
    {
        var provider = CreateProvider();
        var values = new Dictionary<string, string>();
        if (configured != null)
        {
            values["baseUrl"] = configured;
        }

        await provider.ConfigureAsync(new ExchangeRateProviderConfiguration(values));
        var rates = await provider.GetRatesAsync("usd");
        var rate = await provider.GetRateAsync("usd", "eur");

        rates.Success.ShouldBeTrue();
        rates.Rates["EUR"].ShouldBe(0.9m);
        rate.ShouldBe(0.9m);
        _requests.ShouldBe([$"{expected}/latest?base=USD", $"{expected}/latest?base=USD&symbols=EUR"]);
    }

    private FrankfurterExchangeRateProvider CreateProvider()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new StubHandler(_requests)));
        return new FrankfurterExchangeRateProvider(factory.Object, NullLogger<FrankfurterExchangeRateProvider>.Instance);
    }

    private sealed class StubHandler(List<string> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"base":"USD","date":"2026-12-09","rates":{"EUR":0.9}}""", Encoding.UTF8, "application/json")
            });
        }
    }
}
