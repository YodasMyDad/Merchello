using System.Net;
using System.Text;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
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

        field.Key.ShouldBe(FrankfurterExchangeRateProvider.BaseUrlKey);
        field.FieldType.ShouldBe(ConfigurationFieldType.Url);
        field.IsRequired.ShouldBeFalse();
        field.Placeholder.ShouldBe(FrankfurterExchangeRateProvider.DefaultBaseUrl);
    }

    [Fact]
    public void Constructor_UsesNamedFrankfurterHttpClient()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(FrankfurterExchangeRateProvider.HttpClientName))
            .Returns(() => new HttpClient(new StubHandler(_requests)));

        _ = new FrankfurterExchangeRateProvider(factory.Object, NullLogger<FrankfurterExchangeRateProvider>.Instance);

        factory.Verify(f => f.CreateClient(FrankfurterExchangeRateProvider.HttpClientName), Times.Once);
    }

    [Theory]
    [InlineData(null, "https://api.frankfurter.dev/v1")]
    [InlineData("  ", "https://api.frankfurter.dev/v1")]
    [InlineData("not a url", "https://api.frankfurter.dev/v1")]
    [InlineData("ftp://rates.example.com", "https://api.frankfurter.dev/v1")]
    [InlineData("https://rates.example.com/v1?base=USD", "https://api.frankfurter.dev/v1")]
    [InlineData("https://rates.example.com/v1#section", "https://api.frankfurter.dev/v1")]
    [InlineData("https://user:pass@rates.example.com/v1", "https://api.frankfurter.dev/v1")]
    [InlineData("http://169.254.169.254/latest", "https://api.frankfurter.dev/v1")]
    [InlineData("http://metadata.google.internal/computeMetadata/v1", "https://api.frankfurter.dev/v1")]
    [InlineData("http://frankfurter:8080/v1/", "http://frankfurter:8080/v1")]
    [InlineData("http://localhost:8080/v1/", "http://localhost:8080/v1")]
    [InlineData("http://10.0.1.5:8080/v1", "http://10.0.1.5:8080/v1")]
    [InlineData("http://[::1]:8080/v1/", "http://[::1]:8080/v1")]
    [InlineData("https://rates.example.com/frankfurter", "https://rates.example.com/frankfurter")]
    [InlineData("HTTPS://Rates.Example.Com:443/v1///", "https://rates.example.com/v1")]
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

    [Fact]
    public async Task ConfigureAsync_ClearingBaseUrl_ResetsToDefault()
    {
        var provider = CreateProvider();

        await provider.ConfigureAsync(new ExchangeRateProviderConfiguration(new Dictionary<string, string>
        {
            ["baseUrl"] = "http://frankfurter:8080/v1"
        }));
        await provider.GetRatesAsync("usd");

        await provider.ConfigureAsync(new ExchangeRateProviderConfiguration(new Dictionary<string, string>
        {
            ["baseUrl"] = ""
        }));
        await provider.GetRatesAsync("usd");

        await provider.ConfigureAsync(null);
        await provider.GetRatesAsync("usd");

        _requests.ShouldBe([
            "http://frankfurter:8080/v1/latest?base=USD",
            "https://api.frankfurter.dev/v1/latest?base=USD",
            "https://api.frankfurter.dev/v1/latest?base=USD"
        ]);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://rates.example.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http:///v1")]
    [InlineData("https://rates.example.com/v1?foo=bar")]
    [InlineData("https://rates.example.com/v1?")]
    [InlineData("https://rates.example.com/v1#frag")]
    [InlineData("https://rates.example.com/v1#")]
    [InlineData("https://user:secret@rates.example.com/v1")]
    [InlineData("https://user@rates.example.com/v1")]
    [InlineData("https://@rates.example.com/v1")]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://169.254.170.2/v2")]
    [InlineData("http://[::ffff:169.254.169.254]/v1")]
    [InlineData("http://[fe80::1]/v1")]
    [InlineData("http://[fd00:ec2::254]/v1")]
    [InlineData("http://[2002:a9fe:a9fe::1]/v1")]
    [InlineData("http://[64:ff9b::169.254.169.254]/v1")]
    [InlineData("http://0.0.0.0:8080/v1")]
    [InlineData("http://[::]:8080/v1")]
    [InlineData("http://100.100.100.200/latest")]
    [InlineData("http://metadata.google.internal/computeMetadata/v1")]
    [InlineData("http://metadata.google.internal./computeMetadata/v1")]
    [InlineData("http://metadata.goog/computeMetadata/v1")]
    [InlineData("http://instance-data.ec2.internal/latest")]
    public void TryValidateBaseUrl_RejectsMalformedOrUnsafeUrls(string url)
    {
        FrankfurterExchangeRateProvider.TryValidateBaseUrl(url, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(null, "https://api.frankfurter.dev/v1")]
    [InlineData("", "https://api.frankfurter.dev/v1")]
    [InlineData("   ", "https://api.frankfurter.dev/v1")]
    [InlineData("http://frankfurter:8080/v1/", "http://frankfurter:8080/v1")]
    [InlineData("http://localhost:8080/v1", "http://localhost:8080/v1")]
    [InlineData("http://127.0.0.1:8080/v1/", "http://127.0.0.1:8080/v1")]
    [InlineData("http://[::1]:8080/v1/", "http://[::1]:8080/v1")]
    [InlineData("http://10.0.1.5:8080/v1", "http://10.0.1.5:8080/v1")]
    [InlineData("https://rates.example.com/", "https://rates.example.com")]
    [InlineData("  HTTPS://Rates.Example.Com:443/v1/  ", "https://rates.example.com/v1")]
    public void TryValidateBaseUrl_AcceptsValidUrlsAndNormalizes(string? configured, string expected)
    {
        FrankfurterExchangeRateProvider.TryValidateBaseUrl(configured, out var normalized, out var error).ShouldBeTrue();
        error.ShouldBeEmpty();
        normalized.ShouldBe(expected);
    }

    [Fact]
    public async Task CreateMetadataSafeSocketsHttpHandler_DisablesRedirectsAndBlocksMetadataTargets()
    {
        using var handler = UrlSecurityValidator.CreateMetadataSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli);

        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.FromMinutes(10));
        handler.ConnectCallback.ShouldNotBeNull();

        using var client = new HttpClient(handler);
        await Should.ThrowAsync<HttpRequestException>(() => client.GetAsync("http://169.254.169.254/latest/meta-data"));
        await Should.ThrowAsync<HttpRequestException>(() => client.GetAsync("http://metadata.google.internal/computeMetadata/v1"));
        await Should.ThrowAsync<HttpRequestException>(() => client.GetAsync("http://[fd00:ec2::254]/latest/meta-data"));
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
