using Merchello.Core.Locality.Models;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax.Services;

public class TaxOrchestrationServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CalculateAsync_MapsAllowEstimateToProviderRequest(bool allowEstimate)
    {
        var provider = new CapturingTaxProvider();
        var providerManager = new Mock<ITaxProviderManager>();
        providerManager
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(
                provider,
                new TaxProviderSetting
                {
                    ProviderKey = "capturing-provider",
                    IsEnabled = true,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                },
                configuration: null));

        var service = new TaxOrchestrationService(
            providerManager.Object,
            NullLogger<TaxOrchestrationService>.Instance);

        var result = await service.CalculateAsync(
            new TaxOrchestrationRequest
            {
                ShippingAddress = new Address
                {
                    CountryCode = "US",
                    CountyState = new CountyState { RegionCode = "CA" }
                },
                CurrencyCode = "USD",
                LineItems =
                [
                    new TaxableLineItem
                    {
                        Sku = "SKU-1",
                        Name = "Product",
                        Amount = 10m,
                        Quantity = 1,
                        IsTaxable = true
                    }
                ],
                AllowEstimate = allowEstimate
            });

        result.Success.ShouldBeTrue();
        provider.LastRequest.ShouldNotBeNull();
        provider.LastRequest!.IsEstimate.ShouldBe(allowEstimate);
    }

    [Fact]
    public async Task CalculateAsync_MissingShippingCountry_AllowEstimateFalse_UsesCentralizedWithoutFailure()
    {
        var provider = new CapturingTaxProvider();
        var providerManager = new Mock<ITaxProviderManager>();
        providerManager
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(
                provider,
                new TaxProviderSetting
                {
                    ProviderKey = "capturing-provider",
                    IsEnabled = true,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                },
                configuration: null));

        var service = new TaxOrchestrationService(
            providerManager.Object,
            NullLogger<TaxOrchestrationService>.Instance);

        var result = await service.CalculateAsync(
            new TaxOrchestrationRequest
            {
                ShippingAddress = new Address { CountryCode = string.Empty },
                CurrencyCode = "USD",
                LineItems = [],
                AllowEstimate = false
            });

        result.Success.ShouldBeTrue();
        result.UseCentralizedCalculation.ShouldBeTrue();
        result.IsEstimated.ShouldBeFalse();
        result.EstimationReason.ShouldBeNull();
        provider.LastRequest.ShouldBeNull();
    }

    [Fact]
    public async Task CalculateAsync_MissingShippingCountry_AllowEstimateTrue_ReturnsEstimatedCentralized()
    {
        var provider = new CapturingTaxProvider();
        var providerManager = new Mock<ITaxProviderManager>();
        providerManager
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(
                provider,
                new TaxProviderSetting
                {
                    ProviderKey = "capturing-provider",
                    IsEnabled = true,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                },
                configuration: null));

        var service = new TaxOrchestrationService(
            providerManager.Object,
            NullLogger<TaxOrchestrationService>.Instance);

        var result = await service.CalculateAsync(
            new TaxOrchestrationRequest
            {
                ShippingAddress = new Address { CountryCode = string.Empty },
                CurrencyCode = "USD",
                LineItems = [],
                AllowEstimate = true
            });

        result.Success.ShouldBeTrue();
        result.UseCentralizedCalculation.ShouldBeTrue();
        result.IsEstimated.ShouldBeTrue();
        result.EstimationReason.ShouldBe("ShippingAddressMissing");
        provider.LastRequest.ShouldBeNull();
    }

    [Fact]
    public async Task CalculateAsync_ForwardsOriginAddressToExternalProvider()
    {
        var provider = new CapturingTaxProvider();
        var providerManager = new Mock<ITaxProviderManager>();
        providerManager
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(
                provider,
                new TaxProviderSetting
                {
                    ProviderKey = "capturing-provider",
                    IsEnabled = true,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                },
                configuration: null));

        var service = new TaxOrchestrationService(
            providerManager.Object,
            NullLogger<TaxOrchestrationService>.Instance);

        var origin = new Address
        {
            AddressOne = "100 Warehouse Way",
            TownCity = "Seattle",
            PostalCode = "98101",
            CountryCode = "US",
            CountyState = new CountyState { RegionCode = "WA" }
        };

        var result = await service.CalculateAsync(new TaxOrchestrationRequest
        {
            ShippingAddress = new Address
            {
                CountryCode = "US",
                CountyState = new CountyState { RegionCode = "CA" }
            },
            OriginAddress = origin,
            CurrencyCode = "USD",
            LineItems = [new TaxableLineItem { Sku = "SKU-1", Name = "Product", Amount = 25m, Quantity = 1 }],
            AllowEstimate = true
        });

        result.Success.ShouldBeTrue();
        provider.LastRequest.ShouldNotBeNull();
        provider.LastRequest!.OriginAddress.ShouldBeSameAs(origin);
    }

    [Fact]
    public async Task CalculateAsync_WhenCallerCancelsToken_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var providerMock = new Mock<ITaxProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata(
            Alias: "cancellable-provider",
            DisplayName: "Cancellable",
            Icon: null,
            Description: null,
            SupportsRealTimeCalculation: true,
            RequiresApiCredentials: true));
        providerMock
            .Setup(p => p.CalculateOrderTaxAsync(It.IsAny<TaxCalculationRequest>(), It.IsAny<CancellationToken>()))
            .Returns<TaxCalculationRequest, CancellationToken>((_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(TaxCalculationResult.ZeroTax([]));
            });

        var providerManager = new Mock<ITaxProviderManager>();
        providerManager
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(
                providerMock.Object,
                new TaxProviderSetting { ProviderKey = "cancellable-provider", IsEnabled = true },
                configuration: null));

        var service = new TaxOrchestrationService(
            providerManager.Object,
            NullLogger<TaxOrchestrationService>.Instance);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await service.CalculateAsync(new TaxOrchestrationRequest
            {
                ShippingAddress = new Address { CountryCode = "US" },
                CurrencyCode = "USD",
                LineItems = [],
                AllowEstimate = true
            }, cts.Token));
    }
}
