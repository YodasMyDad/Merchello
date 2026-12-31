using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

/// <summary>
/// A feed shows the price that a new shopper from the feed's country pays in the feed's currency: the same Market and
/// price list rules as the shop and the checkout. The store sells in USD; the feeds here are for Germany in EUR
/// (1 USD = 0.80 EUR, 19% German VAT).
/// </summary>
[Collection("Integration Tests")]
public class ProductFeedMarketPricingTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const decimal UsdToEur = 0.80m;
    private const decimal EurToUsd = 1.25m;
    private static readonly XNamespace G = "http://base.google.com/ns/1.0";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloSettings _settings;
    private readonly (bool, bool, bool, string?) _previous;
    private readonly TestDataBuilder _builder;
    private readonly TaxGroup _taxGroup;
    private readonly Warehouse _warehouse;

    public ProductFeedMarketPricingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.SetExchangeRate("USD", "EUR", UsdToEur);
        _fixture.SetExchangeRate("EUR", "USD", EurToUsd);
        _settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        _previous = (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.EnableCrossBorderDynamicVat, _settings.HomeTaxCountryCode);
        SetTaxMode(pricesIncludeTax: false);

        _builder = _fixture.CreateDataBuilder();
        _taxGroup = _builder.CreateTaxGroup("Standard", 20m);
        _taxGroup.Rates.Add(new TaxGroupRate { TaxGroupId = _taxGroup.Id, CountryCode = "DE", TaxPercentage = 19m });
        _taxGroup.Rates.Add(new TaxGroupRate { TaxGroupId = _taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
        _warehouse = _builder.CreateWarehouse("Main", "DE");
        _warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "DE" }]);
    }

    public void Dispose() =>
        (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.EnableCrossBorderDynamicVat, _settings.HomeTaxCountryCode) = _previous!;

    public static TheoryData<string> Channels =>
    [
        Constants.ProductFeedChannels.GoogleShopping,
        Constants.ProductFeedChannels.OpenAi,
        Constants.ProductFeedChannels.Meta
    ];

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task FixedPriceListPrice_IsTheFeedPrice_InEveryChannel(string channel)
    {
        SetTaxMode(pricesIncludeTax: true);
        var product = await AddProductAsync(price: 20m);
        var market = await AddMarketAsync();
        await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 22.99m });

        var feed = await GenerateAsync(CreateFeed(channel));

        feed.ShouldContain("22.99 EUR");
        feed.ShouldNotContain("16.00 EUR");
        (await PayAsync(product)).ShouldBe(22.99m);
    }

    [Fact]
    public async Task PercentageMarket_WithPriceEndings_IsTheFeedPrice()
    {
        SetTaxMode(pricesIncludeTax: true);
        var product = await AddProductAsync(price: 100m);
        await AddMarketAsync(percentage: 5m, rounding: MarketRoundingRule.Dot99);

        var item = await GenerateItemAsync();

        Price(item).ShouldBe("84.99 EUR");
        (await PayAsync(product)).ShouldBe(84.99m);
    }

    [Theory]
    [InlineData(true, false, "80.00 EUR")]
    [InlineData(false, false, "95.20 EUR")]
    [InlineData(true, true, "80.00 EUR")]
    public async Task WithoutAMarketPrice_TheFeedPriceStaysTheConvertedCataloguePrice(bool pricesIncludeTax, bool withPlainMarket, string expected)
    {
        SetTaxMode(pricesIncludeTax);
        var product = await AddProductAsync(price: 100m);
        if (withPlainMarket)
        {
            await AddMarketAsync();
        }

        var item = await GenerateItemAsync();

        Price(item).ShouldBe(expected);
        (await PayAsync(product)).ShouldBe(decimal.Parse(expected.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(false, true, null, "80.00 EUR")]
    [InlineData(true, false, null, "95.20 EUR")]
    [InlineData(false, null, true, "50.00 EUR")]
    [InlineData(true, null, false, "59.50 EUR")]
    [InlineData(true, true, false, "59.50 EUR")]
    public async Task TaxSettingOfMarketAndPriceList_DecidesWhetherTheFeedAddsTax(bool storeIncludesTax, bool? marketIncludesTax, bool? listIncludesTax, string expected)
    {
        SetTaxMode(storeIncludesTax);
        var product = await AddProductAsync(price: 100m);
        var market = await AddMarketAsync(pricesIncludeTax: marketIncludesTax);
        if (listIncludesTax.HasValue)
        {
            await AddPriceListAsync(market, listIncludesTax, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 50m });
        }

        var item = await GenerateItemAsync();

        Price(item).ShouldBe(expected);
        (await PayAsync(product)).ShouldBe(decimal.Parse(expected.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task CrossBorderVat_IsAppliedToAMarketPrice_AsCheckoutDoes()
    {
        SetTaxMode(pricesIncludeTax: true, crossBorder: true);
        var product = await AddProductAsync(price: 100m);
        var market = await AddMarketAsync();
        await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 60m });

        var item = await GenerateItemAsync();

        // 60.00 with 20% home VAT is 50.00 net, and 59.50 with German VAT.
        Price(item).ShouldBe("59.50 EUR");
        (await PayAsync(product)).ShouldBe(59.50m);
    }

    [Fact]
    public async Task PriceListWithACompareAtPrice_IsASaleWithoutTheDatesOfTheProductSale()
    {
        SetTaxMode(pricesIncludeTax: true);
        var product = await AddProductAsync(price: 100m, p =>
        {
            p.OnSale = true;
            p.PreviousPrice = 150m;
            p.SaleEndUtc = DateTime.UtcNow.AddDays(3);
        });
        var market = await AddMarketAsync();
        await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 22.99m, CompareAtPrice = 29.99m });

        var item = await GenerateItemAsync();

        Price(item).ShouldBe("29.99 EUR");
        Value(item, "sale_price").ShouldBe("22.99 EUR");
        Value(item, "sale_price_effective_date").ShouldBeNull();
    }

    [Fact]
    public async Task PriceListWithoutACompareAtPrice_IsNoSale_AlsoWhenTheProductIsOnSale()
    {
        SetTaxMode(pricesIncludeTax: true);
        var product = await AddProductAsync(price: 100m, p =>
        {
            p.OnSale = true;
            p.PreviousPrice = 150m;
        });
        var market = await AddMarketAsync();
        await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 22.99m });

        var item = await GenerateItemAsync(f => f.CustomLabelsJson = Labels("on-sale", "discount-percent"));

        Price(item).ShouldBe("22.99 EUR");
        Value(item, "sale_price").ShouldBeNull();
        Value(item, "custom_label_0").ShouldBe("false");
        Value(item, "custom_label_1").ShouldBeNull();
    }

    [Fact]
    public async Task ProductSaleInAPercentageMarket_KeepsItsDates_AndUsesTheMarketRounding()
    {
        SetTaxMode(pricesIncludeTax: true);
        await AddProductAsync(price: 100m, p =>
        {
            p.OnSale = true;
            p.PreviousPrice = 150m;
            p.SaleEndUtc = DateTime.UtcNow.AddDays(3);
        });
        await AddMarketAsync(percentage: 5m, rounding: MarketRoundingRule.Dot99);

        var item = await GenerateItemAsync();

        Price(item).ShouldBe("126.99 EUR");
        Value(item, "sale_price").ShouldBe("84.99 EUR");
        Value(item, "sale_price_effective_date").ShouldNotBeNull();
    }

    [Fact]
    public async Task PriceForALargerQuantity_IsNotTheFeedPrice()
    {
        SetTaxMode(pricesIncludeTax: true);
        var product = await AddProductAsync(price: 100m);
        var market = await AddMarketAsync();
        await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 10m, MinQuantity = 10 });

        Price(await GenerateItemAsync()).ShouldBe("80.00 EUR");
    }

    [Fact]
    public async Task PriceListForACustomerSegment_IsNotTheFeedPrice()
    {
        SetTaxMode(pricesIncludeTax: true);
        var product = await AddProductAsync(price: 100m);
        var trade = _builder.CreateCustomerSegment("Trade");
        await _builder.SaveChangesAsync();
        await AddMarketAsync();
        await AddPriceListAsync(
            new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.CustomerSegment, CustomerSegmentId = trade.Id },
            null,
            new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 10m });

        Price(await GenerateItemAsync()).ShouldBe("80.00 EUR");
    }

    [Fact]
    public async Task EachStore_UsesItsOwnMarket()
    {
        SetTaxMode(pricesIncludeTax: true);
        var stores = new MerchelloStoreFactory();
        var first = stores.CreateStore("first", "First", "USD", "DE", isDefault: true);
        var second = stores.CreateStore("second", "Second", "USD", "DE");
        _fixture.DbContext.MerchelloStores.AddRange(first, second);
        var product = await AddProductAsync(price: 100m);
        var context = _fixture.GetService<IStoreContext>();
        using (context.BeginScope(first.Id, "first", isDefaultStore: true, isMultiStoreActive: true))
        {
            var market = await AddMarketAsync();
            await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 22.99m });
            Price(await GenerateItemAsync(f => f.StoreId = first.Id)).ShouldBe("22.99 EUR");
        }

        using (context.BeginScope(second.Id, "second", isDefaultStore: false, isMultiStoreActive: true))
        {
            Price(await GenerateItemAsync(f => f.StoreId = second.Id)).ShouldBe("80.00 EUR");
        }
    }

    /// <summary>
    /// A kettle of 120 costs the shop 60 without tax. When the price includes 20% tax, 40 of the 100 is profit.
    /// </summary>
    [Theory]
    [InlineData(false, false, "high_margin")]
    [InlineData(true, false, "medium_margin")]
    [InlineData(true, true, "medium_margin")]
    public async Task MarginLabel_ComparesTheCostWithThePriceWithoutTax(bool pricesIncludeTax, bool crossBorder, string expected)
    {
        SetTaxMode(pricesIncludeTax, crossBorder);
        await AddProductAsync(price: 120m, p => p.CostOfGoods = 60m);

        var item = await GenerateItemAsync(f => f.CustomLabelsJson = Labels("margin-tier"));

        Value(item, "custom_label_0").ShouldBe(expected);
    }

    [Fact]
    public async Task AutomatedDiscountMinimumAndLabels_FollowTheMarketPrice()
    {
        SetTaxMode(pricesIncludeTax: false);
        var product = await AddProductAsync(price: 100m, p => p.CostOfGoods = 50m);
        var market = await AddMarketAsync();
        await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 60m });

        var item = await GenerateItemAsync(f =>
        {
            f.IncludeTaxInPrice = false;
            f.CustomLabelsJson = Labels("margin-tier", "price-tier");
            f.AutoDiscountConfigJson = JsonSerializer.Serialize(
                new ProductFeedAutoDiscountConfig { IsEnabled = true, MinProfitMarginPercent = 50m, GoogleMerchantId = "1" }, JsonOptions);
        });

        // Cost is 50 USD = 40 EUR. The profit is 20 EUR (not 40), and half of it is kept.
        Value(item, "cost_of_goods_sold").ShouldBe("40.00 EUR");
        Value(item, "auto_pricing_min_price").ShouldBe("50.00 EUR");
        Value(item, "custom_label_0").ShouldBe("medium_margin");
        Value(item, "custom_label_1").ShouldBe("mid_range");
    }

    [Fact]
    public async Task Delivery_UsesTheMarketPriceForItsPriceTiers_AndTheTaxSettingOfTheMarket()
    {
        SetTaxMode(pricesIncludeTax: false);
        _fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(19m));
        var option = _builder.CreateShippingOption("Standard", _warehouse, fixedCost: 10m);
        option.PriceTiers.Add(new ShippingPriceTier { ShippingOptionId = option.Id, CountryCode = "*", MinOrderTotal = 200m, Rate = 0m });
        option.PriceTiers.Add(new ShippingPriceTier { ShippingOptionId = option.Id, CountryCode = "*", MinOrderTotal = 0m, MaxOrderTotal = 199.99m, Rate = 10m });
        var cheapInMarket = await AddProductAsync(price: 300m);
        var market = await AddMarketAsync(shippingPricesIncludeTax: true);
        await AddPriceListAsync(market, new UpsertPriceListEntryDto { ProductId = cheapInMarket.Id, CurrencyCode = "EUR", Price = 50m });

        var item = await GenerateItemAsync(f => f.OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions { IncludeShippingRates = true }, JsonOptions));

        // 50 EUR is 62.50 USD, so delivery is not free, and 10 USD = 8 EUR already includes tax.
        item.Element(G + "shipping")!.Element(G + "price")!.Value.ShouldBe("8.00 EUR");
    }

    [Fact]
    public async Task NumberOfQueries_DoesNotGrowWithTheNumberOfProducts()
    {
        SetTaxMode(pricesIncludeTax: true);
        var market = await AddMarketAsync();
        await AddProductsWithListPriceAsync(market, 5);
        var few = await CountQueriesAsync(expectedItems: 5);
        await AddProductsWithListPriceAsync(market, 45);

        var many = await CountQueriesAsync(expectedItems: 50);

        many.ShouldBe(few);
    }

    private async Task<int> CountQueriesAsync(int expectedItems)
    {
        var counter = new QueryCountingInterceptor();
        var scopes = _fixture.CreateScopeProvider(counter);
        var services = _fixture.ServiceProvider;
        var markets = ActivatorUtilities.CreateInstance<MarketService>(services, scopes);
        var lists = ActivatorUtilities.CreateInstance<PriceListService>(services, scopes);
        var prices = ActivatorUtilities.CreateInstance<PriceResolutionService>(services, markets, lists);
        var generator = CreateGenerator<GoogleProductFeedGenerator>(scopes, prices, markets);

        var xml = (await generator.GenerateAsync(CreateFeed())).Xml;

        XDocument.Parse(xml).Descendants(G + "price").Select(p => p.Value).ShouldBe(Enumerable.Repeat("22.99 EUR", expectedItems));
        return counter.Count;
    }

    private async Task AddProductsWithListPriceAsync(Market market, int count)
    {
        var entries = new List<UpsertPriceListEntryDto>();
        for (var i = 0; i < count; i++)
        {
            var product = await AddProductAsync(price: 100m);
            entries.Add(new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 22.99m });
        }

        await AddPriceListAsync(market, [.. entries]);
    }

    /// <summary>What a new shopper in Germany who shops in EUR pays for one product.</summary>
    private async Task<decimal> PayAsync(Product product)
    {
        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket("EUR");
        basket.ShippingAddress = new Address { CountryCode = "DE" };
        basket.BillingAddress = new Address { CountryCode = "DE" };
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 1), "DE");
        await checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "DE" });
        basket.Errors.ShouldBeEmpty();
        return Math.Round(basket.Total * UsdToEur, 2, MidpointRounding.AwayFromZero);
    }

    private void SetTaxMode(bool pricesIncludeTax, bool crossBorder = false) =>
        (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.EnableCrossBorderDynamicVat, _settings.HomeTaxCountryCode) =
            (pricesIncludeTax, false, crossBorder, "GB");

    private async Task<Product> AddProductAsync(decimal price, Action<Product>? configure = null)
    {
        var root = _builder.CreateProductRoot("Kettle", _taxGroup);
        _builder.AddWarehouseToProductRoot(root, _warehouse);
        var product = _builder.CreateProduct("Kettle", root, price);
        product.Url = $"/kettle-{product.Id:N}";
        product.Images = ["https://cdn.example.com/kettle.jpg"];
        _builder.CreateProductWarehouse(product, _warehouse, stock: 100);
        configure?.Invoke(product);
        await _builder.SaveChangesAsync();
        return product;
    }

    private async Task<Market> AddMarketAsync(
        decimal percentage = 0m,
        MarketRoundingRule rounding = MarketRoundingRule.None,
        bool? pricesIncludeTax = null,
        bool? shippingPricesIncludeTax = null)
    {
        var created = await _fixture.GetService<IMarketService>().CreateMarketAsync(new CreateMarketDto
        {
            Name = "Germany",
            Alias = "de",
            CurrencyCode = "EUR",
            CountryCodes = ["DE"],
            PercentageAdjustment = percentage,
            RoundingRule = rounding,
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    private Task AddPriceListAsync(Market market, params UpsertPriceListEntryDto[] entries) => AddPriceListAsync(market, null, entries);

    private Task AddPriceListAsync(Market market, bool? pricesIncludeTax, params UpsertPriceListEntryDto[] entries) =>
        AddPriceListAsync(
            new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = market.Id },
            pricesIncludeTax,
            entries);

    private async Task AddPriceListAsync(PriceListAssignmentInputDto assignment, bool? pricesIncludeTax, params UpsertPriceListEntryDto[] entries)
    {
        var service = _fixture.GetService<IPriceListService>();
        var list = await service.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "List",
            Alias = $"list-{Guid.NewGuid():N}",
            CurrencyCode = "EUR",
            PricesIncludeTax = pricesIncludeTax,
            Assignments = [assignment]
        });
        list.Success.ShouldBeTrue();
        (await service.UpsertEntriesAsync(list.ResultObject!.Id, [.. entries])).Success.ShouldBeTrue();
    }

    private static ProductFeed CreateFeed(string channel = Constants.ProductFeedChannels.GoogleShopping) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Germany",
        Slug = "germany",
        Channel = channel,
        IsEnabled = true,
        CountryCode = "DE",
        CurrencyCode = "EUR",
        LanguageCode = "de"
    };

    private static string Labels(params string[] resolvers) => JsonSerializer.Serialize(
        resolvers.Select((alias, slot) => new ProductFeedCustomLabelConfig { Slot = slot, SourceType = "resolver", ResolverAlias = alias }).ToList(),
        JsonOptions);

    private async Task<XElement> GenerateItemAsync(Action<ProductFeed>? configure = null)
    {
        var feed = CreateFeed();
        configure?.Invoke(feed);
        return XDocument.Parse(await GenerateAsync(feed)).Descendants("item").Single();
    }

    private async Task<string> GenerateAsync(ProductFeed feed) => feed.Channel switch
    {
        Constants.ProductFeedChannels.OpenAi => (await CreateGenerator<OpenAiProductFeedGenerator>().GenerateAsync(feed)).Content,
        Constants.ProductFeedChannels.Meta => (await CreateGenerator<SocialProductFeedGenerator>().GenerateAsync(feed)).Content,
        _ => (await CreateGenerator<GoogleProductFeedGenerator>().GenerateAsync(feed)).Content
    };

    private T CreateGenerator<T>(params object[] services)
    {
        IProductFeedValueResolver[] resolvers =
            [new ProductFeedOnSaleResolver(), new ProductFeedDiscountPercentResolver(), new ProductFeedMarginTierResolver(), new ProductFeedPriceTierResolver()];
        var registry = new Mock<IProductFeedResolverRegistry>();
        registry.Setup(x => x.GetResolvers()).Returns(resolvers);
        registry.Setup(x => x.GetResolver(It.IsAny<string>())).Returns((string alias) => resolvers.FirstOrDefault(r => r.Alias == alias));
        var media = new Mock<IProductFeedMediaUrlResolver>();
        media.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? value) => value);
        var shippingProviders = new Mock<IShippingProviderManager>();
        shippingProviders.Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return ActivatorUtilities.CreateInstance<T>(_fixture.ServiceProvider, [registry.Object, media.Object, shippingProviders.Object, .. services]);
    }

    private static string? Price(XElement item) => Value(item, "price");

    private static string? Value(XElement item, string name) => item.Element(G + name)?.Value;
}
