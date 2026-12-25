using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Site.Category.Controllers;
using Merchello.Site.Category.Models;
using Merchello.Site.Category.Services;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Logging;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Infrastructure.Persistence;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using CategoryModel = Umbraco.Cms.Web.Common.PublishedModels.Category;

namespace Merchello.Tests.StarterSite;

/// <summary>
/// The category page of the starter site: the price slider and its filter must agree with the prices on the cards.
/// </summary>
[Collection("Integration Tests")]
public class CategoryPageTests
{
    private readonly ServiceTestFixture _fixture;

    public CategoryPageTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task Slider_MixedTaxCollection_IsTheSameOnEveryPage()
    {
        // Sorted by price, page 1 holds only 20% goods and page 2 only 0% goods.
        var collection = await SeedAsync((20m, 12, 10m), (0m, 3, 50m));
        var context = Display(displayIncTax: true);

        var pageOne = await OpenAsync(collection, context, page: 1);
        var pageTwo = await OpenAsync(collection, context, page: 2);

        pageTwo.Products.Items.Count().ShouldBe(3);
        Slider(pageTwo).ShouldBe(Slider(pageOne));
    }

    [Fact]
    public async Task Slider_MixedTaxCollection_CoversEveryShownPrice()
    {
        var collection = await SeedAsync((20m, 3, 100m), (0m, 3, 10m));
        var context = Display(displayIncTax: true, exchangeRate: 1.25m, currency: "EUR");

        var page = await OpenAsync(collection, context);
        var (min, max) = ShownRange(page, page.SliderMin, page.SliderMax);
        var prices = await ShownPricesAsync(page.Products.Items, context);

        min.ShouldBeLessThanOrEqualTo(prices.Values.Min());
        max.ShouldBeGreaterThanOrEqualTo(prices.Values.Max());
    }

    [Theory]
    [InlineData(true, false, 1.0, "GBP")]
    [InlineData(true, false, 1.27, "EUR")]
    [InlineData(true, false, 187.3, "JPY")]
    [InlineData(true, true, 1.27, "EUR")]
    [InlineData(false, false, 1.27, "EUR")]
    public async Task PriceFilter_MixedTaxCollection_ReturnsExactlyTheProductsShownInTheRange(
        bool displayIncTax, bool catalogIncTax, double exchangeRate, string currency)
    {
        var collection = await SeedAsync((20m, 8, 18.99m), (5m, 8, 19.49m), (0m, 8, 20.25m));
        var context = Display(displayIncTax, catalogIncTax, (decimal)exchangeRate, currency);
        var all = await ShownPricesAsync(await AllProductsAsync(collection), context);

        for (var chosenMin = 19m; chosenMin <= 25m; chosenMin++)
        {
            var chosenMax = chosenMin + 2m;
            var page = await OpenAsync(collection, context, minPrice: chosenMin, maxPrice: chosenMax);
            var (shownMin, shownMax) = ShownRange(page, page.MinPrice ?? page.SliderMin, page.MaxPrice ?? page.SliderMax);
            var expected = all.Where(p => p.Value >= shownMin && p.Value <= shownMax).Select(p => p.Key).ToList();

            page.Products.TotalItems.ShouldBe(expected.Count, $"{chosenMin}-{chosenMax} shows {shownMin}-{shownMax}");
            page.Products.Items.Select(p => p.Id).ShouldBeSubsetOf(expected);
        }
    }

    [Fact]
    public async Task PriceFilter_WithNoMatches_KeepsTheSliderOfTheCollection()
    {
        var collection = await SeedAsync((20m, 2, 10m), (0m, 2, 90m));
        var context = Display(displayIncTax: true);

        var unfiltered = await OpenAsync(collection, context);
        var empty = await OpenAsync(collection, context, minPrice: 40m, maxPrice: 60m);

        empty.Products.TotalItems.ShouldBe(0);
        empty.HasPriceSlider.ShouldBeTrue();
        Slider(empty).ShouldBe(Slider(unfiltered));
    }

    [Fact]
    public async Task Slider_CollectionWithOneRate_KeepsTheTaxNote()
    {
        var collection = await SeedAsync((20m, 3, 10m));
        // Another tax group in the shop that is not in this collection
        _fixture.CreateDataBuilder().CreateTaxGroup("Zero", 0m);
        await _fixture.DbContext.SaveChangesAsync();

        var page = await OpenAsync(collection, Display(displayIncTax: true));

        page.PriceFilterTaxRate.ShouldBe(20m);
        page.SliderMin.ShouldBe(10m);
        page.SliderMax.ShouldBe(12m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slider_MarketWithItsOwnPrices_FollowsTheCards(bool displayIncTax)
    {
        var collection = await SeedAsync((20m, 5, 100m));
        using (var scope = _fixture.CreateScope())
        {
            var market = await scope.ServiceProvider.GetRequiredService<IMarketService>().CreateMarketAsync(new CreateMarketDto
            {
                Name = "UK half price",
                CountryCodes = ["GB"],
                CurrencyCode = "GBP",
                PercentageAdjustment = -50m,
                IsActive = true
            });
            market.Success.ShouldBeTrue();
        }

        var context = Display(displayIncTax);
        var all = await ShownPricesAsync(await AllProductsAsync(collection), context);
        var page = await OpenAsync(collection, context);
        var (min, max) = ShownRange(page, page.SliderMin, page.SliderMax);
        min.ShouldBeInRange(all.Values.Min() - 1.2m, all.Values.Min());
        max.ShouldBeInRange(all.Values.Max(), all.Values.Max() + 1.2m);

        var filtered = await OpenAsync(collection, context, minPrice: page.SliderMin + 1);
        var (chosen, _) = ShownRange(filtered, filtered.MinPrice!.Value, filtered.SliderMax);
        filtered.Products.TotalItems.ShouldBe(all.Values.Count(p => p >= chosen));
        filtered.Products.TotalItems.ShouldBeInRange(1, 4);
    }

    [Fact]
    public async Task Slider_HomeTaxReplacedByTheDestinations_FollowsTheCards()
    {
        var collection = await SeedAsync((20m, 5, 120m));
        var taxGroup = await _fixture.DbContext.TaxGroups.SingleAsync();
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "HU", TaxPercentage = 27m });
        await _fixture.DbContext.SaveChangesAsync();
        var context = Display(displayIncTax: true, catalogIncTax: true) with
        {
            TaxCountryCode = "HU",
            CrossBorderHomeTaxCountryCode = "GB"
        };

        var page = await OpenAsync(collection, context);
        var cards = await ShownPricesAsync(page.Products.Items, context);
        cards.Values.Min().ShouldBe(127m);
        ShownRange(page, page.SliderMin, page.SliderMax).Min.ShouldBe(127m);

        var filtered = await OpenAsync(collection, context, minPrice: 122m);
        var (chosen, _) = ShownRange(filtered, filtered.MinPrice!.Value, filtered.SliderMax);
        filtered.Products.TotalItems.ShouldBe(cards.Values.Count(p => p >= chosen));
        filtered.Products.TotalItems.ShouldBe(3);
    }

    [Fact]
    public async Task PriceFilter_PagesThroughAllMatchesInOrder()
    {
        var collection = await SeedAsync((20m, 10, 30m), (0m, 10, 31m), (0m, 2, 900m));
        var context = Display(displayIncTax: true);

        var pageOne = await OpenAsync(collection, context, maxPrice: 60m, page: 1);
        var pageTwo = await OpenAsync(collection, context, maxPrice: 60m, page: 2);
        var pastTheEnd = await OpenAsync(collection, context, maxPrice: 60m, page: 9);

        pageOne.Products.TotalItems.ShouldBe(20);
        pageOne.Products.Items.Count().ShouldBe(12);
        pageTwo.Products.Items.Count().ShouldBe(8);
        pageOne.Products.Items.Concat(pageTwo.Products.Items).Select(p => p.Id).Distinct().Count().ShouldBe(20);
        pastTheEnd.CurrentPage.ShouldBe(2);
        pastTheEnd.Products.Items.Select(p => p.Id).ShouldBe(pageTwo.Products.Items.Select(p => p.Id));
    }

    [Theory]
    [InlineData(ProductOrderBy.PriceAsc, null)]
    [InlineData(ProductOrderBy.PriceDesc, null)]
    [InlineData(ProductOrderBy.PriceAsc, 21)]
    [InlineData(ProductOrderBy.PriceDesc, 21)]
    public async Task Grid_SortedByPrice_FollowsThePricesOnTheCards(ProductOrderBy orderBy, int? minPrice)
    {
        // Without tax the first group is cheaper, with tax the groups run through each other
        var collection = await SeedAsync((20m, 8, 20m), (0m, 8, 21.50m));
        var context = Display(displayIncTax: true);

        var pageOne = await OpenAsync(collection, context, minPrice, page: 1, orderBy: orderBy);
        var pageTwo = await OpenAsync(collection, context, minPrice, page: 2, orderBy: orderBy);

        var cards = pageOne.Products.Items.Concat(pageTwo.Products.Items).ToList();
        var shown = await ShownPricesAsync(cards, context);
        var prices = cards.Select(p => shown[p.Id]).ToList();
        prices.Count.ShouldBe(pageOne.Products.TotalItems);
        prices.ShouldBe(orderBy == ProductOrderBy.PriceAsc ? prices.Order() : prices.OrderDescending());
    }

    [Fact]
    public async Task Grid_LeavesOutProductsThatAreNotPublished()
    {
        var collection = await SeedAsync((20m, 2, 10m));
        var draft = (await AllProductsAsync(collection))[0].ProductRootId;
        (await _fixture.DbContext.RootProducts.FindAsync(draft))!.Status = ProductStatus.Draft;
        await _fixture.DbContext.SaveChangesAsync();

        var page = await OpenAsync(collection, Display(displayIncTax: true));

        page.Products.Items.ShouldHaveSingleItem().ProductRootId.ShouldNotBe(draft);
    }

    [Theory]
    [InlineData(ProductOrderBy.PriceAsc)]
    [InlineData(ProductOrderBy.PriceDesc)]
    [InlineData(ProductOrderBy.Popularity)]
    [InlineData(ProductOrderBy.DateCreated)]
    [InlineData(ProductOrderBy.DateUpdated)]
    [InlineData(ProductOrderBy.ProductRoot)]
    [InlineData(ProductOrderBy.ProductRootDesc)]
    public async Task PriceFilter_KeepsTheOrderAndTheOtherFilters(ProductOrderBy orderBy)
    {
        var data = _fixture.CreateDataBuilder();
        var collection = data.CreateProductCollection();
        var type = data.CreateProductType();
        var taxGroups = new[] { data.CreateTaxGroup("Standard", 20m), data.CreateTaxGroup("Zero", 0m) };
        var red = AddColor("Red");
        var order = data.CreateOrder(status: OrderStatus.Completed);
        for (var i = 0; i < 40; i++)
        {
            // Every value differs, so there is only one right order, and it differs per sort option
            var root = data.CreateProductRoot($"{(i % 4 == 0 ? "Mug" : "Shirt")} {i * 7 % 40:00}", taxGroups[i % 2], type);
            root.Collections.Add(collection);
            root.Vendor = i % 5 == 0 ? "Acme" : null;
            var plain = data.CreateProduct($"{root.RootName} plain", root, 10m + i * 3 % 40);
            var colored = data.CreateProduct($"{root.RootName} red", root, 100m + i * 11 % 40);
            colored.Default = false;
            if (i % 3 > 0) colored.Filters.Add(red);
            if (i % 6 == 1) plain.Filters.Add(red);
            foreach (var product in new[] { plain, colored })
            {
                product.DateCreated = DateTime.UtcNow.AddHours(-(i * 13 % 40));
                product.DateUpdated = DateTime.UtcNow.AddHours(-(i * 17 % 40));
                if (i % 7 == 0) data.CreateLineItem(order, product, quantity: 1 + i);
            }
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var context = Display(displayIncTax: true);

        foreach (var filterKeys in new List<Guid>?[] { null, [red.Id] })
        {
            foreach (var search in new[] { null, "SHIRT", "acme" })
            {
                var everything = await OpenAllPagesAsync(null);
                var shown = await ShownPricesAsync(everything, context);
                var middle = shown.Values.Order().ElementAt(shown.Count / 3);
                var dearer = await OpenAllPagesAsync(middle);

                dearer.Count.ShouldBeInRange(1, everything.Count - 1);
                dearer.Select(p => p.Id).ShouldBe(everything.Where(p => shown[p.Id] >= middle).Select(p => p.Id));

                async Task<List<Product>> OpenAllPagesAsync(decimal? minPrice)
                {
                    List<Product> products = [];
                    CategoryPageViewModel page;
                    do
                    {
                        page = await OpenAsync(collection, context, minPrice, page: products.Count / 12 + 1,
                            orderBy: orderBy, filterKeys: filterKeys, search: search);
                        products.AddRange(page.Products.Items);
                    }
                    while (products.Count < page.Products.TotalItems);
                    return products;
                }
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slider_OptionFilter_CoversTheVariantsOnTheCards(bool displayIncTax)
    {
        // The card of the shirt shows the red variant, which costs more than any default variant
        var data = _fixture.CreateDataBuilder();
        var collection = data.CreateProductCollection();
        var type = data.CreateProductType();
        var red = AddColor("Red");
        foreach (var (name, price, taxRate) in new[] { ("Shirt", 10m, 20m), ("Mug", 20m, 0m) })
        {
            var root = data.CreateProductRoot(name, data.CreateTaxGroup(name, taxRate), type);
            root.Collections.Add(collection);
            data.CreateProduct(name, root, price);
            var variant = data.CreateProduct($"{name} red", root, price * 3);
            variant.Default = false;
            if (name == "Shirt") variant.Filters.Add(red);
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var context = Display(displayIncTax);

        var unfiltered = await OpenAsync(collection, context);
        var filtered = await OpenAsync(collection, context, filterKeys: [red.Id]);

        unfiltered.SliderMax.ShouldBe(20m);
        filtered.Products.Items.ShouldHaveSingleItem().Price.ShouldBe(30m);
        filtered.SliderMin.ShouldBe(unfiltered.SliderMin);
        filtered.SliderMax.ShouldBe(displayIncTax ? 36m : 30m);
        (await OpenAsync(collection, context, minPrice: 25m, filterKeys: [red.Id])).Products.TotalItems.ShouldBe(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(11)]
    public async Task HugePageNumber_ShowsTheLastPage(int? minPrice)
    {
        var collection = await SeedAsync((20m, 14, 10m));

        var page = await OpenAsync(collection, Display(displayIncTax: false), minPrice, page: int.MaxValue);

        page.CurrentPage.ShouldBe(2);
        page.Products.Items.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(50)]
    public async Task LargeCategory_IsNeverAskedForWithAListOfItsProducts(int? minPrice)
    {
        // SQL Server chooses very slow plans for long lists of ids, and whole products take long to load
        var collection = await SeedAsync((20m, 150, 10m), (0m, 150, 10m));
        var context = Display(displayIncTax: true);
        using var commands = new CommandRecorder();

        var page = await OpenAsync(collection, context, minPrice);

        page.Products.Items.Count().ShouldBe(12);
        commands.All.ShouldNotBeEmpty();
        commands.All.ShouldAllBe(c => c.IdCount <= 12);
    }

    private ProductFilter AddColor(string name)
    {
        var group = new ProductFilterGroupFactory().Create("Color");
        var color = new ProductFilterFactory().Create(name, group.Id);
        group.Filters.Add(color);
        _fixture.DbContext.Add(group);
        return color;
    }

    /// <summary>Per rate: how many products, and the price of the first. Each next one costs 1 more.</summary>
    private async Task<ProductCollection> SeedAsync(params (decimal Rate, int Count, decimal FirstPrice)[] goods)
    {
        var data = _fixture.CreateDataBuilder();
        var collection = data.CreateProductCollection();
        var type = data.CreateProductType();
        foreach (var (rate, count, firstPrice) in goods)
        {
            var taxGroup = data.CreateTaxGroup($"VAT {rate} {firstPrice}", rate);
            for (var i = 0; i < count; i++)
            {
                var root = data.CreateProductRoot($"VAT {rate} product {i}", taxGroup, type);
                root.Collections.Add(collection);
                data.CreateProduct(root.RootName!, root, firstPrice + i);
            }
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return collection;
    }

    private static StorefrontDisplayContext Display(
        bool displayIncTax, bool catalogIncTax = false, decimal exchangeRate = 1m, string currency = "GBP") =>
        new(currency, currency, currency == "JPY" ? 0 : 2, exchangeRate, "GBP", displayIncTax, "GB", null)
        {
            CatalogPricesIncludeTax = catalogIncTax
        };

    private async Task<CategoryPageViewModel> OpenAsync(
        ProductCollection collection,
        StorefrontDisplayContext context,
        decimal? minPrice = null,
        decimal? maxPrice = null,
        int page = 1,
        ProductOrderBy orderBy = ProductOrderBy.PriceAsc,
        List<Guid>? filterKeys = null,
        string? search = null)
    {
        using var scope = _fixture.CreateScope();
        var services = scope.ServiceProvider;
        var storefront = new Mock<IStorefrontContextService>();
        storefront.Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(context);

        var controller = new CategoryController(
            Mock.Of<IUmbracoContextAccessor>(),
            Mock.Of<IUmbracoDatabaseFactory>(),
            ServiceContext.CreatePartial(),
            AppCaches.Disabled,
            Mock.Of<IProfilingLogger>(),
            Mock.Of<IPublishedUrlProvider>(),
            services.GetRequiredService<IProductService>(),
            new ProductFilterService(
                services.GetRequiredService<IEFCoreScopeProvider<Merchello.Core.Data.MerchelloDbContext>>(),
                new ProductFilterGroupFactory(),
                new ProductFilterFactory(),
                NullLogger<ProductFilterService>.Instance),
            storefront.Object,
            ActivatorUtilities.CreateInstance<CategoryPriceService>(services))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext(), RouteData = new RouteData() },
            TempData = Mock.Of<ITempDataDictionary>()
        };

        var result = await controller.Category(
            CategoryContent(collection), filterKeys, minPrice, maxPrice, search, orderBy, page);
        return result.ShouldBeOfType<ViewResult>().Model.ShouldBeOfType<CategoryModel>().ViewModel;
    }

    private static CategoryModel CategoryContent(ProductCollection collection)
    {
        var property = new Mock<IPublishedProperty>();
        property.SetupGet(p => p.Alias).Returns("collection");
        property.Setup(p => p.HasValue(It.IsAny<string?>(), It.IsAny<string?>())).Returns(true);
        property.Setup(p => p.GetValue(It.IsAny<string?>(), It.IsAny<string?>())).Returns(new[] { collection });
        var content = new Mock<IPublishedContent>();
        content.Setup(c => c.GetProperty("collection")).Returns(property.Object);
        return new CategoryModel(content.Object, Mock.Of<IPublishedValueFallback>());
    }

    private async Task<List<Product>> AllProductsAsync(ProductCollection collection)
    {
        using var scope = _fixture.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IProductService>().QueryProducts(
            new() { CollectionIds = [collection.Id], AmountPerPage = 1000 })).Items.ToList();
    }

    /// <summary>The prices as the product cards show them.</summary>
    private async Task<Dictionary<Guid, decimal>> ShownPricesAsync(
        IEnumerable<Product> products, StorefrontDisplayContext context)
    {
        using var scope = _fixture.CreateScope();
        var services = scope.ServiceProvider;
        Dictionary<Guid, decimal> prices = [];
        foreach (var product in products)
        {
            prices[product.Id] = (await StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync(
                product,
                context,
                services.GetRequiredService<ITaxService>(),
                services.GetRequiredService<ICurrencyService>(),
                services.GetRequiredService<IPriceResolutionService>())).Amount;
        }

        return prices;
    }

    /// <summary>What the slider writes next to its thumbs, as in PriceRangeSliderViewComponent and Category.cshtml.</summary>
    private static (decimal Min, decimal Max) ShownRange(CategoryPageViewModel page, decimal min, decimal max)
    {
        var context = page.DisplayContext!;
        var multiplier = context.GetCatalogPriceDisplayMultiplier(page.PriceFilterTaxRate, page.PriceFilterHasMixedTax, page.PriceFilterHomeTaxRate);
        return (
            Math.Round(min * multiplier, context.DecimalPlaces, MidpointRounding.AwayFromZero),
            Math.Round(max * multiplier, context.DecimalPlaces, MidpointRounding.AwayFromZero));
    }

    private static (decimal, decimal, decimal, bool) Slider(CategoryPageViewModel page) =>
        (page.SliderMin, page.SliderMax, page.PriceFilterTaxRate, page.PriceFilterHasMixedTax);
}
