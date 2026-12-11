using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Xunit;

namespace Merchello.Tests.MilestoneP4;

[Collection("Integration Tests")]
public class MarketsAndPriceListsIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IMarketService _marketService;
    private readonly IPriceListService _priceListService;
    private readonly IPriceResolutionService _priceResolutionService;
    private readonly ICheckoutService _checkoutService;
    private readonly IInvoiceService _invoiceService;
    private readonly IMerchelloMultiStoreService _multiStoreService;
    private readonly IStoreContext _storeContext;

    public MarketsAndPriceListsIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _marketService = _fixture.GetService<IMarketService>();
        _priceListService = _fixture.GetService<IPriceListService>();
        _priceResolutionService = _fixture.GetService<IPriceResolutionService>();
        _checkoutService = _fixture.GetService<ICheckoutService>();
        _invoiceService = _fixture.GetService<IInvoiceService>();
        _multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        _storeContext = _fixture.GetService<IStoreContext>();
    }

    [Fact]
    public async Task MarketsCrud_CountryResolution_AndStoreScopedFilteredUniqueAliases()
    {
        var euCreate = await _marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "European Union",
            Alias = "eu",
            CurrencyCode = "EUR",
            DefaultCulture = "de-DE",
            PricesIncludeTax = true,
            PercentageAdjustment = 5m,
            RoundingRule = MarketRoundingRule.Dot99,
            CountryCodes = ["DE", "FR", "NL"]
        });
        euCreate.Success.ShouldBeTrue();
        euCreate.ResultObject.ShouldNotBeNull();

        // Duplicate alias in the same store must fail
        var dup = await _marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "EU Dup",
            Alias = "eu",
            CurrencyCode = "EUR"
        });
        dup.Success.ShouldBeFalse();

        // Country lookup resolves EU market for DE/FR
        var resolvedDe = await _marketService.ResolveMarketForCountryAsync("DE");
        resolvedDe.ShouldNotBeNull();
        resolvedDe.Id.ShouldBe(euCreate.ResultObject!.Id);

        // Second store can legally reuse the same alias "eu" via filtered unique index (StoreId IS NOT NULL)
        var store2 = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Secondary Brand",
            StoreKey = "brand-b",
            StoreCurrencyCode = "GBP"
        });
        store2.Success.ShouldBeTrue();

        using (_storeContext.BeginScope(store2.ResultObject!.Id, store2.ResultObject.StoreKey, isDefaultStore: false))
        {
            var store2Eu = await _marketService.CreateMarketAsync(new CreateMarketDto
            {
                Name = "Brand B EU",
                Alias = "eu",
                CurrencyCode = "EUR",
                CountryCodes = ["DE"]
            });
            store2Eu.Success.ShouldBeTrue();
            store2Eu.ResultObject!.StoreId.ShouldBe(store2.ResultObject.Id);
        }
    }

    [Fact]
    public async Task PriceResolutionService_EnforcesStrictFourTierPriority_AndQuantityBreaks()
    {
        var productId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();
        _fixture.SetExchangeRate("USD", "EUR", 0.92m);

        var euMarket = (await _marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "EU",
            Alias = "eu-tier-test",
            CurrencyCode = "EUR",
            PercentageAdjustment = 10m, // +10%
            RoundingRule = MarketRoundingRule.Dot99,
            CountryCodes = ["DE"]
        })).ResultObject!;

        // Tier 4: Live FX fallback when no market matches (GB -> USD->EUR 0.92)
        var tier4 = await _priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = productId,
            BasePriceInStoreCurrency = 100m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "EUR",
            CountryCode = "GB"
        });
        tier4.Source.ShouldBe("LiveExchangeRate");
        tier4.UnitPrice.ShouldBe(92.00m);
        tier4.IsFixedPresentmentOverride.ShouldBeFalse();

        // Tier 3: Market formula (+10% * 0.92 = 101.20 -> Dot99 = 101.99)
        var tier3 = await _priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = productId,
            BasePriceInStoreCurrency = 100m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "EUR",
            CountryCode = "DE"
        });
        tier3.Source.ShouldBe("MarketFormula");
        tier3.UnitPrice.ShouldBe(101.99m);
        tier3.MarketId.ShouldBe(euMarket.Id);

        // Create Tier 2 Market Fixed Price List (€89.95 fixed!)
        var marketPl = (await _priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "EU Fixed Retail",
            Alias = "eu-fixed",
            CurrencyCode = "EUR",
            Priority = 100,
            Assignments =
            [
                new PriceListAssignmentInputDto
                {
                    AssignmentType = PriceListAssignmentType.Market,
                    MarketId = euMarket.Id
                }
            ]
        })).ResultObject!;

        await _priceListService.UpsertEntriesAsync(marketPl.Id,
        [
            new UpsertPriceListEntryDto { ProductId = productId, CurrencyCode = "EUR", Price = 89.95m, MinQuantity = 1 }
        ]);

        var tier2 = await _priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = productId,
            BasePriceInStoreCurrency = 100m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "EUR",
            CountryCode = "DE"
        });
        tier2.Source.ShouldBe("MarketPriceList");
        tier2.UnitPrice.ShouldBe(89.95m);
        tier2.IsFixedPresentmentOverride.ShouldBeTrue();
        tier2.PriceListId.ShouldBe(marketPl.Id);

        // Create Tier 1 Wholesale CustomerSegment Price List with quantity break (1+ = €75.00, 10+ = €60.00)
        var wholesalePl = (await _priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "B2B Wholesale",
            Alias = "b2b-wholesale",
            CurrencyCode = "EUR",
            Priority = 50,
            Assignments =
            [
                new PriceListAssignmentInputDto
                {
                    AssignmentType = PriceListAssignmentType.CustomerSegment,
                    CustomerSegmentId = segmentId
                }
            ]
        })).ResultObject!;

        await _priceListService.UpsertEntriesAsync(wholesalePl.Id,
        [
            new UpsertPriceListEntryDto { ProductId = productId, CurrencyCode = "EUR", Price = 75.00m, MinQuantity = 1 },
            new UpsertPriceListEntryDto { ProductId = productId, CurrencyCode = "EUR", Price = 60.00m, MinQuantity = 10 }
        ]);

        var tier1Single = await _priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = productId,
            BasePriceInStoreCurrency = 100m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "EUR",
            CountryCode = "DE",
            Quantity = 2,
            CustomerSegmentIds = [segmentId]
        });
        tier1Single.Source.ShouldBe("MemberTierPriceList");
        tier1Single.UnitPrice.ShouldBe(75.00m);

        var tier1Bulk = await _priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = productId,
            BasePriceInStoreCurrency = 100m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "EUR",
            CountryCode = "DE",
            Quantity = 12,
            CustomerSegmentIds = [segmentId]
        });
        tier1Bulk.Source.ShouldBe("MemberTierPriceList");
        tier1Bulk.UnitPrice.ShouldBe(60.00m);
    }

    [Fact]
    public async Task FixedPresentmentPriceOverride_PreservesExactPresentmentCharge_AndLocksFxForStoreCurrencyReporting()
    {
        // Store currency = USD, Customer presentment currency = EUR
        // Presentment -> Store rate: 1 EUR = 1.137 USD (awkward rate that would normally cause penny drift on round-trip)
        // Fixed EUR price list override = EXACT €29.99!
        _fixture.SetExchangeRate("EUR", "USD", 1.137m);

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        builder.AddServiceRegion(warehouse, "DE");
        var taxGroup = builder.CreateTaxGroup("Zero Tax", 0m);
        var productRoot = builder.CreateProductRoot("Fixed Price Lamp", taxGroup);
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        var product = builder.CreateProduct("Fixed Price Lamp", productRoot, price: 35.00m);
        builder.CreateProductWarehouse(product, warehouse, stock: 50);
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        await builder.SaveChangesAsync();

        var basket = _checkoutService.CreateBasket("EUR", "€");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        // Set exact fixed EUR presentment override €29.99 on the line item (stored basket unit remains store currency)
        lineItem.Amount = Math.Round(29.99m * 1.137m, 2);
        lineItem.PresentmentUnitPriceOverride = 29.99m;
        await _checkoutService.AddToBasketAsync(basket, lineItem, "DE");

        Address CreateGermanAddress() => new()
        {
            Name = "Hans Mueller",
            Email = "hans@example.de",
            AddressOne = "Hauptstrasse 1",
            TownCity = "Berlin",
            PostalCode = "10115",
            Country = "Germany",
            CountryCode = "DE"
        };

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateGermanAddress(),
            ShippingAddress = CreateGermanAddress(),
            ShippingSameAsBilling = true
        };

        var invoiceResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);
        invoiceResult.Success.ShouldBeTrue(string.Join("; ", invoiceResult.Messages.Select(m => m.Message)));
        var invoice = invoiceResult.ResultObject!;

        invoice.CurrencyCode.ShouldBe("EUR");
        invoice.StoreCurrencyCode.ShouldBe("USD");
        invoice.PricingExchangeRate.ShouldBe(1.137m);

        // Customer is charged EXACT €29.99 (ZERO reverse-FX drift!)
        var createdProductLine = invoice.Orders!.SelectMany(o => o.LineItems!).First(li => li.LineItemType == Merchello.Core.Accounting.Models.LineItemType.Product);
        createdProductLine.Amount.ShouldBe(29.99m);
        invoice.Total.ShouldBe(29.99m);

        // Reporting *InStoreCurrency populated accurately using locked FX rate
        invoice.TotalInStoreCurrency.ShouldNotBeNull();
        invoice.TotalInStoreCurrency!.Value.ShouldBe(Math.Round(29.99m * 1.137m, 2));
    }

    [Fact]
    public async Task ListMarketsTool_SingletonScopeFactory_EnforcesCatalogReadRbac()
    {
        await _marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "Nordics",
            Alias = "nordics",
            CurrencyCode = "DKK",
            CountryCodes = ["DK", "SE", "NO"]
        });

        // Denied when user lacks CatalogRead
        var deniedAuth = new Mock<IMerchelloAIToolAuthorizer>();
        deniedAuth.Setup(a => a.HasPermission(MerchelloPermissions.Catalog.Read)).Returns(false);

        var deniedServices = new ServiceCollection();
        deniedServices.AddScoped(_ => deniedAuth.Object);
        deniedServices.AddScoped(_ => _marketService);
        deniedServices.AddScoped(_ => _priceListService);
        using var deniedSp = deniedServices.BuildServiceProvider();

        var deniedTool = new ListMarketsTool(deniedSp.GetRequiredService<IServiceScopeFactory>());
        var deniedResult = await ((IAITool)deniedTool).ExecuteAsync(new StoreScopedToolArgs(), CancellationToken.None);
        deniedResult.ShouldNotBeNull();
        deniedResult.ToString()!.ShouldContain("Unauthorized", Case.Insensitive);

        // Allowed when user has CatalogRead
        var allowedAuth = new Mock<IMerchelloAIToolAuthorizer>();
        allowedAuth.Setup(a => a.HasPermission(MerchelloPermissions.Catalog.Read)).Returns(true);

        var allowedServices = new ServiceCollection();
        allowedServices.AddScoped(_ => allowedAuth.Object);
        allowedServices.AddScoped(_ => _marketService);
        allowedServices.AddScoped(_ => _priceListService);
        using var allowedSp = allowedServices.BuildServiceProvider();

        var allowedTool = new ListMarketsTool(allowedSp.GetRequiredService<IServiceScopeFactory>());
        var allowedResult = await ((IAITool)allowedTool).ExecuteAsync(new StoreScopedToolArgs(), CancellationToken.None);
        allowedResult.ShouldNotBeNull();
        var serialized = System.Text.Json.JsonSerializer.Serialize(allowedResult);
        serialized.ShouldContain("Nordics");
        serialized.ShouldContain("DKK");
    }
}
