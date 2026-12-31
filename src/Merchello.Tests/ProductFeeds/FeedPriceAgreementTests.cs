using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Extensions;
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
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using System.Globalization;
using Xunit.Abstractions;

namespace Merchello.Tests.ProductFeeds;

/// <summary>
/// Random shops: the price in the feed is the price on the product page, in the storefront API, in the basket and on the order.
/// </summary>
[Collection("Integration Tests")]
public class FeedPriceAgreementTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private static readonly XNamespace G = "http://base.google.com/ns/1.0";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record Row(string Shop, string Kind, decimal Feed, decimal? FeedRegular, decimal Api, decimal? ApiCompare, decimal Paid, decimal PaidNet);

    [Theory]
    [InlineData("GB", "https://shop.example/lamp?utm_source=google")]
    [InlineData("DE", "https://shop.example/lamp?shippingCountry=DE&utm_source=google")]
    public async Task Link_NamesTheCountryOnlyWhenItIsNotTheDefault(string country, string expected)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var (oldCountry, oldWebsite) = (settings.DefaultShippingCountry, settings.Store.WebsiteUrl);
        try
        {
            (settings.DefaultShippingCountry, settings.Store.WebsiteUrl) = ("GB", "https://shop.example");
            var b = fixture.CreateDataBuilder();
            var warehouse = b.CreateWarehouse("Main", "GB");
            b.AddServiceRegion(warehouse, country);
            var root = b.CreateProductRoot("Lamp");
            root.RootUrl = "lamp";
            b.AddWarehouseToProductRoot(root, warehouse);
            var product = b.CreateProduct("Lamp", root, 10m);
            product.Url = null;
            product.Images = ["https://cdn.example.com/k.jpg"];
            b.CreateProductWarehouse(product, warehouse, 5);
            await b.SaveChangesAsync();
            var feed = new ProductFeed
            {
                Id = Guid.NewGuid(), Name = "F", Slug = "f", Channel = Constants.ProductFeedChannels.GoogleShopping, IsEnabled = true,
                CountryCode = country, CurrencyCode = settings.StoreCurrencyCode, LanguageCode = "en",
                OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions { UtmSource = "google" }, JsonOptions)
            };

            var items = XDocument.Parse((await CreateGenerator<GoogleProductFeedGenerator>().GenerateAsync(feed)).Content).Descendants("item").ToList();

            items.Single().Element(G + "link")!.Value.ShouldBe(expected);
        }
        finally
        {
            (settings.DefaultShippingCountry, settings.Store.WebsiteUrl) = (oldCountry, oldWebsite);
        }
    }

    [Fact]
    public void Link_KeepsItsEscapedCharacters()
    {
        const string link = "https://shop.example/tea%20caf%C3%A9?size=a%26b";

        ProductFeedValueHelpers.AppendShippingCountry(link, "de").ShouldBe($"{link}&shippingCountry=DE");
        ProductFeedValueHelpers.AppendUtmParameters(link, "google", null, null).ShouldBe($"{link}&utm_source=google");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FeedPrice_IsWhatTheShopShows_AndWhatAnOrderCosts(int seed)
    {
        var r = new Random(seed);
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var old = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode, settings.DefaultShippingCountry);
        var rows = new List<Row>();
        var problems = new List<string>();
        try
        {
            for (var s = 0; s < 30; s++)
            {
                fixture.ResetDatabase();
                fixture.ResetMocks();
                T Pick<T>(params T[] v) => v[r.Next(v.Length)];
                var storeCur = Pick("USD", "GBP", "JPY");
                var feedCur = Pick("EUR", "JPY", storeCur, "EUR");
                var country = Pick("DE", "DE", "GB", "US");
                var rate = storeCur == feedCur ? 1m
                    : storeCur == "JPY" ? Math.Round(0.004m + ((decimal)r.NextDouble() * 0.004m), 6)
                    : feedCur == "JPY" ? Math.Round(130m + ((decimal)r.NextDouble() * 60m), 4)
                    : Math.Round(0.7m + ((decimal)r.NextDouble() * 0.7m), 6);
                if (storeCur != feedCur)
                {
                    fixture.SetExchangeRate(storeCur, feedCur, rate);
                    fixture.SetExchangeRate(feedCur, storeCur, 1m / rate);
                }

                settings.StoreCurrencyCode = storeCur;
                settings.PricesIncludeTax = r.Next(2) == 0;
                settings.ShippingPricesIncludeTax = false;
                settings.EnableCrossBorderDynamicVat = r.Next(3) == 0;
                settings.HomeTaxCountryCode = "GB";
                settings.DefaultShippingCountry = "GB";

                var b = fixture.CreateDataBuilder();
                var tax = b.CreateTaxGroup("Standard", 0m);
                tax.Rates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = "DE", TaxPercentage = 19m });
                tax.Rates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = "GB", TaxPercentage = 20m });
                tax.Rates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = "US", TaxPercentage = Pick(0m, 7.25m) });
                var type = b.CreateProductType("T", "t");
                var wh = b.CreateWarehouse("Main", "GB");
                wh.SetServiceRegions([new WarehouseServiceRegion { CountryCode = country }]);
                var delivery = b.CreateShippingOption("Free", wh, fixedCost: 0m);
                var products = new List<Product>();
                for (var i = 0; i < 6; i++)
                {
                    var root = b.CreateProductRoot($"P{i}", tax, type);
                    root.RootUrl = $"p{i}-{s}-{seed}";
                    b.AddWarehouseToProductRoot(root, wh);
                    var price = storeCur == "JPY" ? r.Next(50, 60000) : Math.Round(0.5m + ((decimal)r.NextDouble() * 300m), 2);
                    var p = b.CreateProduct($"P{i}", root, price);
                    p.Url = $"/p{i}";
                    p.Images = ["https://cdn.example.com/k.jpg"];
                    if (r.Next(2) == 0)
                    {
                        p.OnSale = true;
                        p.PreviousPrice = storeCur == "JPY" ? price + r.Next(1, 5000) : price + Math.Round((decimal)r.NextDouble() * 60m, 2);
                        var w = r.Next(4);
                        if (w == 1) p.SaleStartUtc = DateTime.UtcNow.AddDays(2);
                        if (w == 2) p.SaleEndUtc = DateTime.UtcNow.AddDays(-2);
                        if (w == 3) { p.SaleStartUtc = DateTime.UtcNow.AddDays(-2); p.SaleEndUtc = DateTime.UtcNow.AddDays(2); }
                    }

                    b.CreateProductWarehouse(p, wh, 100);
                    products.Add(p);
                }

                await b.SaveChangesAsync();

                var hasMarket = r.Next(4) != 0;
                Market? market = null;
                var pct = 0m; var rounding = MarketRoundingRule.None; bool? marketTax = null; bool? listTax = null;
                var listed = new HashSet<Guid>();
                if (hasMarket)
                {
                    pct = Pick(0m, 0m, 5m, -7.5m, 12.34m);
                    rounding = Pick(MarketRoundingRule.None, MarketRoundingRule.None, MarketRoundingRule.Dot99, MarketRoundingRule.Dot95, MarketRoundingRule.NearestWhole);
                    marketTax = Pick<bool?>(null, null, true, false);
                    var created = await fixture.GetService<IMarketService>().CreateMarketAsync(new CreateMarketDto
                    {
                        Name = "M", Alias = "m", CurrencyCode = feedCur, CountryCodes = [country], PercentageAdjustment = pct, RoundingRule = rounding, PricesIncludeTax = marketTax
                    });
                    created.Success.ShouldBeTrue();
                    market = created.ResultObject!;
                    listTax = Pick<bool?>(null, null, true, false);
                    var lists = fixture.GetService<IPriceListService>();
                    var list = await lists.CreatePriceListAsync(new CreatePriceListDto
                    {
                        Name = "L", Alias = "l", CurrencyCode = feedCur, PricesIncludeTax = listTax,
                        Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = market.Id }]
                    });
                    list.Success.ShouldBeTrue();
                    var entries = products.Where(_ => r.Next(3) == 0).Select(p =>
                    {
                        var v = feedCur == "JPY" ? r.Next(100, 60000) : Math.Round(1m + ((decimal)r.NextDouble() * 300m), 2);
                        listed.Add(p.Id);
                        return new UpsertPriceListEntryDto { ProductId = p.Id, CurrencyCode = feedCur, Price = v, CompareAtPrice = r.Next(2) == 0 ? v + 10m : null };
                    }).ToList();
                    if (entries.Count > 0) (await lists.UpsertEntriesAsync(list.ResultObject!.Id, entries)).Success.ShouldBeTrue();
                }

                var storeGross = settings.PricesIncludeTax;
                var catalogGross = marketTax ?? storeGross;
                var shop = $"{storeCur}>{feedCur} {country} rate {rate} storeGross {storeGross} xb {settings.EnableCrossBorderDynamicVat} market {(hasMarket ? $"{pct}/{rounding}/{marketTax}" : "-")} listTax {listTax}";
                var feed = new ProductFeed { Id = Guid.NewGuid(), Name = "F", Slug = "f", Channel = Constants.ProductFeedChannels.GoogleShopping, IsEnabled = true, CountryCode = country, CurrencyCode = feedCur, LanguageCode = "en" };
                var items = XDocument.Parse((await CreateGenerator<GoogleProductFeedGenerator>().GenerateAsync(feed)).Content).Descendants("item").ToDictionary(i => i.Element(G + "id")!.Value);
                items.Count.ShouldBe(products.Count, shop);
                feed.Channel = Constants.ProductFeedChannels.OpenAi;
                var openAi = (await CreateGenerator<OpenAiProductFeedGenerator>().GenerateAsync(feed)).Content;

                var gross = country != "US";
                var ctx = new Mock<IStorefrontContextService>();
                var display = new StorefrontDisplayContext(
                    feedCur, feedCur, feedCur == "JPY" ? 0 : 2, rate, storeCur, gross, country, null) { CatalogPricesIncludeTax = catalogGross, CrossBorderHomeTaxCountryCode = settings.EnableCrossBorderDynamicVat ? "GB" : null };
                ctx.Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(display);
                var prices = ActivatorUtilities.CreateInstance<PriceResolutionService>(fixture.ServiceProvider, new CurrencyConversionService(fixture.GetService<ICurrencyService>()));
                var catalog = ActivatorUtilities.CreateInstance<StorefrontCatalogService>(fixture.GetService<IServiceProvider>(), ctx.Object, prices);

                foreach (var p in products)
                {
                    var item = items[p.Id.ToString()];
                    var (reg, sale) = (Money(item, "price")!.Value, Money(item, "sale_price"));
                    var feedPrice = sale ?? reg;
                    openAi.ShouldContain(feedPrice.ToString(feedCur == "JPY" ? "F0" : "F2", CultureInfo.InvariantCulture));
                    var api = (await catalog.GetProductAsync(p.ProductRoot.RootUrl!))!.Variants.Single();
                    var (paid, net, basketUnit) = await OrderAsync(p, country, feedCur, wh, delivery, display);
                    var page = (await StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync(
                        p, display, fixture.GetService<ITaxService>(), fixture.GetService<ICurrencyService>(), prices)).Amount;
                    if (page != api.Price)
                        problems.Add($"PAGE: page {page} api {api.Price} [{shop}] base {p.Price}");
                    // A shop that enters prices with tax but shows them without still has them with tax in the basket
                    var isShownOnOneBasis = gross || !catalogGross;
                    if (page != basketUnit && !settings.EnableCrossBorderDynamicVat && isShownOnOneBasis)
                        problems.Add($"BASKET: page {page} basket {basketUnit} order {paid} [{shop}] base {p.Price}");
                    var kind = listed.Contains(p.Id) ? "list" : hasMarket && (pct != 0m || rounding != MarketRoundingRule.None) ? "formula" : storeCur == feedCur ? "same-currency" : "live";
                    rows.Add(new Row(shop, kind, feedPrice, sale.HasValue ? reg : null, api.Price, api.CompareAtPrice, paid, net));
                    var expected = gross ? paid : net;
                    var unit = feedCur == "JPY" ? 1m : 0.01m;
                    var size = Math.Abs(feedPrice - expected) <= unit ? "one unit" : "MORE";
                    if (feedPrice != expected)
                        problems.Add($"ORDER {size} xb {settings.EnableCrossBorderDynamicVat} {(feedPrice == api.Price ? "feed = api" : "feed != api")} {kind}: feed {feedPrice} order {paid} (net {net}) api {api.Price} [{shop}] base {p.Price} prev {p.PreviousPrice}");
                    if (feedPrice != api.Price && !settings.EnableCrossBorderDynamicVat)
                        problems.Add($"API {kind}: feed {feedPrice} api {api.Price} order {paid} (net {net}) [{shop}] base {p.Price} prev {p.PreviousPrice}");
                    if (sale.HasValue && api.CompareAtPrice != reg && !settings.EnableCrossBorderDynamicVat)
                        problems.Add($"COMPARE {kind}: feed {reg} api {api.CompareAtPrice} [{shop}]");
                    if (!sale.HasValue && api.CompareAtPrice > api.Price)
                        problems.Add($"NOSALE {kind}: api compares {api.CompareAtPrice} [{shop}]");
                }
            }
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) = old!;
        }

        foreach (var g in rows.GroupBy(x => x.Kind)) output.WriteLine($"{g.Key}: {g.Count()} products");
        var summary = string.Join("\n", problems.GroupBy(p => p[..p.IndexOf(':')]).Select(g => $"{g.Key} x{g.Count()}"));
        problems.ShouldBeEmpty($"{rows.Count} products\n{summary}\n{string.Join("\n", problems.Take(60))}");
    }

    private async Task<(decimal Total, decimal Net, decimal BasketUnit)> OrderAsync(
        Product product, string country, string currency, Warehouse wh, ShippingOption delivery, StorefrontDisplayContext display)
    {
        var checkout = fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket(currency);
        Address NewAddress() => new() { Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "X", PostalCode = "10115", Country = country, CountryCode = country };
        basket.ShippingAddress = NewAddress();
        basket.BillingAddress = NewAddress();
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 1), country);
        await checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = country, ShippingAmountOverride = 0m });
        basket.Errors.ShouldBeEmpty();
        var basketUnit = basket.LineItems.Single().GetDisplayLineItemUnitPrice(display, fixture.GetService<ICurrencyService>());
        var created = await fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, new CheckoutSession
        {
            BasketId = basket.Id, BillingAddress = NewAddress(), ShippingAddress = NewAddress(),
            SelectedShippingOptions = new Dictionary<Guid, string> { [wh.Id] = $"so:{delivery.Id}" }
        }, suppressNotifications: true);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        var invoice = created.ResultObject!;
        fixture.DbContext.ChangeTracker.Clear();
        invoice.CurrencyCode.ShouldBe(currency);
        return (invoice.Total, invoice.Total - invoice.Tax, basketUnit);
    }

    private static decimal? Money(XElement item, string name) =>
        item.Element(G + name)?.Value is { } v ? decimal.Parse(v.Split(' ')[0], CultureInfo.InvariantCulture) : null;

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
        return ActivatorUtilities.CreateInstance<T>(fixture.ServiceProvider, [registry.Object, media.Object, shippingProviders.Object, .. services]);
    }
}
