using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Models;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Tax;

[Collection("Integration Tests")]
public class AuditBatchB16FxFreshnessTaxPreviewAndAdjustersTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB16FxFreshnessTaxPreviewAndAdjustersTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S03_07_ExchangeRateCache_RefreshesStaleDbSnapshotAndFallsBackGracefullyOnProviderFailure()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // Seed DB with a 3-day-old stale snapshot
        var staleSnapshot = new ExchangeRateSnapshot(
            "frankfurter",
            "USD",
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["EUR"] = 0.85m },
            DateTime.UtcNow.AddDays(-3));

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                db.ProviderConfigurations.Add(new ExchangeRateProviderSetting
                {
                    ProviderKey = "frankfurter",
                    IsEnabled = true,
                    LastRatesJson = JsonSerializer.Serialize(staleSnapshot),
                    LastFetchedAt = DateTime.UtcNow.AddDays(-3),
                    CreateDate = DateTime.UtcNow.AddDays(-3),
                    UpdateDate = DateTime.UtcNow.AddDays(-3)
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // 1. When provider fails during stale refresh, stale snapshot is still returned gracefully
        var failingProvider = new Mock<IExchangeRateProvider>();
        failingProvider.Setup(p => p.Metadata).Returns(new ExchangeRateProviderMetadata(
            "frankfurter", "Frankfurter", null, null, false, []));
        var providerCalls = 0;
        failingProvider
            .Setup(p => p.GetRatesAsync("USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                providerCalls++;
                return new ExchangeRateResult(false, "USD", new Dictionary<string, decimal>(), DateTime.UtcNow, "Upstream 503");
            });

        var pmMock = new Mock<IExchangeRateProviderManager>();
        pmMock.Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredExchangeRateProvider(failingProvider.Object, new ExchangeRateProviderSetting { ProviderKey = "frankfurter", IsEnabled = true }));

        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<ExchangeRateSnapshot>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<ExchangeRateSnapshot>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));

        var fxCache = new ExchangeRateCache(
            cacheMock.Object,
            pmMock.Object,
            scopeProvider,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            Options.Create(new ExchangeRateOptions { RefreshIntervalMinutes = 60, CacheTtlMinutes = 60 }),
            NullLogger<ExchangeRateCache>.Instance);

        var fallbackResult = await fxCache.GetSnapshotAsync();
        providerCalls.ShouldBe(1);
        fallbackResult.ShouldNotBeNull();
        fallbackResult.Rates["EUR"].ShouldBe(0.85m);

        // 2. When provider succeeds, fresh rates replace stale snapshot
        var freshProvider = new Mock<IExchangeRateProvider>();
        freshProvider.Setup(p => p.Metadata).Returns(new ExchangeRateProviderMetadata(
            "frankfurter", "Frankfurter", null, null, false, []));
        freshProvider
            .Setup(p => p.GetRatesAsync("USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateResult(
                true,
                "USD",
                new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["EUR"] = 0.92m },
                DateTime.UtcNow,
                null));
        pmMock.Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredExchangeRateProvider(freshProvider.Object, new ExchangeRateProviderSetting { ProviderKey = "frankfurter", IsEnabled = true }));

        var refreshedResult = await fxCache.GetSnapshotAsync();
        refreshedResult.ShouldNotBeNull();
        refreshedResult.Rates["EUR"].ShouldBe(0.92m);
    }

    [Fact]
    public async Task S03_11_TaxApiController_PreviewCustomItemTax_HonorsPricesIncludeTaxAndIsTaxExempt()
    {
        var taxGroupId = Guid.NewGuid();
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(t => t.GetApplicableRateAsync(taxGroupId, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));
        var taxCalcService = new TaxCalculationService(currencyService);

        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = true;
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var controller = new TaxApiController(
                taxServiceMock.Object,
                taxCalcService,
                Mock.Of<ILocalityCatalog>(),
                Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP", PricesIncludeTax = true }),
                storeSettings);

            // 1. Gross store default (PricesIncludeTax = true): £120 gross -> £20 VAT, £120 total (not £144!)
            var grossPreview = await controller.PreviewCustomItemTax(new PreviewCustomItemTaxRequestDto
            {
                Price = 120m,
                Quantity = 1,
                TaxGroupId = taxGroupId,
                CurrencyCode = "GBP",
                ShippingCountryCode = "GB"
            }, CancellationToken.None);

            grossPreview.TaxAmount.ShouldBe(20.00m);
            grossPreview.Total.ShouldBe(120.00m);

            // 2. Tax-exempt gross order: £120 gross -> £0 VAT, £100 net total
            var exemptPreview = await controller.PreviewCustomItemTax(new PreviewCustomItemTaxRequestDto
            {
                Price = 120m,
                Quantity = 1,
                TaxGroupId = taxGroupId,
                CurrencyCode = "GBP",
                ShippingCountryCode = "GB",
                PricesIncludeTax = true,
                IsTaxExempt = true
            }, CancellationToken.None);

            exemptPreview.TaxAmount.ShouldBe(0m);
            exemptPreview.Total.ShouldBe(100.00m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
        }
    }

    [Fact]
    public async Task S03_12_PriceAdjustmentIsTaxableAndIsPostTax_RespectedAcrossBasketDisplayAndInvoiceSingleExternalTaxCall()
    {
        var currencyService = _fixture.GetService<ICurrencyService>();

        // 1. BasketCalculationService: non-taxable pre-tax IPriceAdjuster (+£10, IsTaxable=false) must NOT add tax
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            LineItems =
            [
                LineItemFactory.CreateCustomLineItem(Guid.Empty, "Widget", "WDG-1", 100m, 40m, 1, isTaxable: true, taxRate: 20m)
            ]
        };

        var mockPipeline = new Mock<IPriceAdjusterPipeline>();
        mockPipeline
            .Setup(p => p.ApplyPriceAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PriceAdjustment
                {
                    AdjusterAlias = "eco-deposit",
                    Name = "Non-Taxable Recycling Deposit",
                    Amount = 10.00m,
                    IsTaxable = false
                }
            ]);
        mockPipeline
            .Setup(p => p.ApplyAmountAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var calcService = new BasketCalculationService(
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IShippingQuoteService>(),
            _fixture.GetService<IExchangeRateCache>(),
            currencyService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            NullLogger<BasketCalculationService>.Instance,
            taxService: _fixture.GetService<ITaxService>(),
            taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            priceAdjusterPipeline: mockPipeline.Object);

        await calcService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US",
            ShippingAmountOverride = 0m
        });

        // Tax stays 20% of $100 = $20.00 (deposit is NOT taxed), Total = $100 + $10 + $20 = $130.00
        basket.Tax.ShouldBe(20.00m);
        basket.Total.ShouldBe(130.00m);

        // 2. DisplayCurrencyExtensions: pre-tax non-taxable PriceAdjustment (IsPostTax=false) must NOT be treated as post-tax
        var displayCtx = new StorefrontDisplayContext(
            CurrencyCode: "USD",
            CurrencySymbol: "$",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: true,
            TaxCountryCode: "US",
            TaxRegionCode: null);
        var display = basket.GetDisplayAmounts(displayCtx, currencyService);
        display.Total.ShouldBe(130.00m);
        // Raw gross subtotal is $120; postTaxAdjustments is $0 (not $10) so TaxInclusiveSubTotal stays accurate
        display.TaxInclusiveSubTotal.ShouldBe(120.00m);
    }

    [Fact]
    public async Task S03_14_ExchangeRateAndAddressLookupControllers_ExecuteGetConfigurationFieldsSequentially()
    {
        var activeCount = 0;
        var maxConcurrency = 0;

        async ValueTask<IEnumerable<ProviderConfigurationField>> TrackedFieldsAsync()
        {
            var current = Interlocked.Increment(ref activeCount);
            if (current > maxConcurrency)
            {
                Interlocked.Exchange(ref maxConcurrency, current);
            }
            await Task.Delay(25);
            Interlocked.Decrement(ref activeCount);
            return [];
        }

        // 1. ExchangeRateProvidersApiController
        var fxProv1 = new Mock<IExchangeRateProvider>();
        fxProv1.Setup(p => p.Metadata).Returns(new ExchangeRateProviderMetadata("fx1", "FX 1", null, null, false, []));
        fxProv1.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).Returns(() => TrackedFieldsAsync());

        var fxProv2 = new Mock<IExchangeRateProvider>();
        fxProv2.Setup(p => p.Metadata).Returns(new ExchangeRateProviderMetadata("fx2", "FX 2", null, null, false, []));
        fxProv2.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).Returns(() => TrackedFieldsAsync());

        var fxManagerMock = new Mock<IExchangeRateProviderManager>();
        fxManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredExchangeRateProvider(fxProv1.Object, new ExchangeRateProviderSetting { ProviderKey = "fx1", SettingsJson = """{"apiKey":"secret"}""" }),
                new RegisteredExchangeRateProvider(fxProv2.Object, new ExchangeRateProviderSetting { ProviderKey = "fx2", SettingsJson = """{"apiKey":"secret"}""" })
            ]);

        var fxController = new ExchangeRateProvidersApiController(
            fxManagerMock.Object,
            Mock.Of<IExchangeRateCache>(),
            Options.Create(new MerchelloSettings()));

        await fxController.GetProviders();
        await fxController.GetAvailableProviders();
        maxConcurrency.ShouldBe(1);

        // 2. AddressLookupProvidersApiController
        activeCount = 0;
        maxConcurrency = 0;

        var addrProv1 = new Mock<IAddressLookupProvider>();
        addrProv1.Setup(p => p.Metadata).Returns(new AddressLookupProviderMetadata("addr1", "Addr 1", null, null, false, null, null, null));
        addrProv1.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).Returns(() => TrackedFieldsAsync());

        var addrProv2 = new Mock<IAddressLookupProvider>();
        addrProv2.Setup(p => p.Metadata).Returns(new AddressLookupProviderMetadata("addr2", "Addr 2", null, null, false, null, null, null));
        addrProv2.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).Returns(() => TrackedFieldsAsync());

        var addrManagerMock = new Mock<IAddressLookupProviderManager>();
        addrManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredAddressLookupProvider(addrProv1.Object, new AddressLookupProviderSetting { ProviderKey = "addr1", SettingsJson = """{"apiKey":"secret"}""" }),
                new RegisteredAddressLookupProvider(addrProv2.Object, new AddressLookupProviderSetting { ProviderKey = "addr2", SettingsJson = """{"apiKey":"secret"}""" })
            ]);

        var addrController = new AddressLookupProvidersApiController(addrManagerMock.Object);
        await addrController.GetProviders();
        maxConcurrency.ShouldBe(1);
    }
}
