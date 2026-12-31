using Merchello.Controllers;
using Merchello.Core.ExchangeRates.Dtos;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Controllers;

public class ExchangeRateProvidersApiControllerTests
{
    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://rates.example.com")]
    [InlineData("https://rates.example.com/v1?base=USD")]
    [InlineData("https://rates.example.com/v1#frag")]
    [InlineData("https://user:pass@rates.example.com/v1")]
    [InlineData("http://169.254.169.254/latest")]
    [InlineData("http://metadata.google.internal/computeMetadata/v1")]
    public async Task SaveProviderSettings_FrankfurterWithInvalidBaseUrl_ReturnsBadRequestWithoutSaving(string invalidUrl)
    {
        var (controller, providerManagerMock, cacheMock) = CreateControllerWithFrankfurter();

        var result = await controller.SaveProviderSettings(
            "frankfurter",
            new SaveExchangeRateProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["baseUrl"] = invalidUrl
                }
            });

        var badRequest = result.ShouldBeOfType<BadRequestObjectResult>();
        badRequest.Value.ShouldBeOfType<string>().ShouldNotBeNullOrWhiteSpace();
        providerManagerMock.Verify(
            m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        cacheMock.Verify(c => c.InvalidateAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SaveProviderSettings_FrankfurterWithValidBaseUrl_NormalizesAndPersists()
    {
        Dictionary<string, string>? savedSettings = null;
        var (controller, providerManagerMock, cacheMock) = CreateControllerWithFrankfurter(saved => savedSettings = saved);

        var result = await controller.SaveProviderSettings(
            "frankfurter",
            new SaveExchangeRateProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["BaseUrl"] = "  HTTPS://Rates.Example.Com:443/v1/  "
                }
            });

        result.ShouldBeOfType<OkObjectResult>();
        savedSettings.ShouldNotBeNull();
        savedSettings.ShouldContainKeyAndValue("baseUrl", "https://rates.example.com/v1");
        providerManagerMock.Verify(
            m => m.SaveProviderSettingsAsync("frankfurter", It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        cacheMock.Verify(c => c.InvalidateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SaveProviderSettings_FrankfurterWithBlankBaseUrl_RemovesKeyAndPersists()
    {
        Dictionary<string, string>? savedSettings = null;
        var (controller, providerManagerMock, cacheMock) = CreateControllerWithFrankfurter(saved => savedSettings = saved);

        var result = await controller.SaveProviderSettings(
            "frankfurter",
            new SaveExchangeRateProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["baseUrl"] = "   "
                }
            });

        result.ShouldBeOfType<OkObjectResult>();
        savedSettings.ShouldNotBeNull();
        savedSettings.ShouldNotContainKey("baseUrl");
        providerManagerMock.Verify(
            m => m.SaveProviderSettingsAsync("frankfurter", It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        cacheMock.Verify(c => c.InvalidateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetSnapshot_GivesTheFetchTimeOfTheRates_NotOfTheSharedProviderSetting()
    {
        var fetchedAtUtc = new DateTime(2026, 3, 2, 9, 30, 0, DateTimeKind.Utc);
        var (controller, providerManagerMock, cacheMock) = CreateControllerWithFrankfurter();
        providerManagerMock
            .Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredExchangeRateProvider(
                Mock.Of<IExchangeRateProvider>(),
                new ExchangeRateProviderSetting { ProviderKey = "frankfurter", LastFetchedAt = fetchedAtUtc.AddHours(5) }));
        cacheMock
            .Setup(c => c.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateSnapshot("frankfurter", "USD", new() { ["GBP"] = 0.8m }, fetchedAtUtc.Date)
            {
                FetchedAtUtc = fetchedAtUtc
            });

        var result = await controller.GetSnapshot();

        var dto = result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ExchangeRateSnapshotDto>();
        dto.LastFetchedAt.ShouldBe(fetchedAtUtc);
        dto.TimestampUtc.ShouldBe(fetchedAtUtc.Date);
    }

    private static (
        ExchangeRateProvidersApiController Controller,
        Mock<IExchangeRateProviderManager> ProviderManagerMock,
        Mock<IExchangeRateCache> CacheMock) CreateControllerWithFrankfurter(
        Action<Dictionary<string, string>>? onSave = null)
    {
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        var provider = new FrankfurterExchangeRateProvider(
            httpClientFactory.Object,
            NullLogger<FrankfurterExchangeRateProvider>.Instance);
        var registered = new RegisteredExchangeRateProvider(
            provider,
            new ExchangeRateProviderSetting
            {
                ProviderKey = "frankfurter",
                IsEnabled = true
            });

        var providerManagerMock = new Mock<IExchangeRateProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registered]);
        providerManagerMock
            .Setup(m => m.SaveProviderSettingsAsync(
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, Dictionary<string, string>, CancellationToken>((_, settings, _) => onSave?.Invoke(settings))
            .ReturnsAsync(true);

        var cacheMock = new Mock<IExchangeRateCache>();
        cacheMock.Setup(c => c.InvalidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var controller = new ExchangeRateProvidersApiController(
            providerManagerMock.Object,
            cacheMock.Object,
            Options.Create(new MerchelloSettings()));

        return (controller, providerManagerMock, cacheMock);
    }
}
