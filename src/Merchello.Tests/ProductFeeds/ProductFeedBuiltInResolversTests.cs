using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

[Collection("Integration Tests")]
public class ProductFeedBuiltInResolversTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;

    public ProductFeedBuiltInResolversTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _scopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
    }

    [Fact]
    public async Task BestSellersAndSalesRankResolvers_PreloadOnceAndExcludeCancelledOrders()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Main", "US");

        var root = dataBuilder.CreateProductRoot("Sales Test Root", taxGroup);
        var topUnitProduct = dataBuilder.CreateProduct("High Volume", root, price: 10m);
        var topRevenueProduct = dataBuilder.CreateProduct("High Revenue", root, price: 200m);
        var cancelledOnlyProduct = dataBuilder.CreateProduct("Cancelled Only", root, price: 500m);
        var noSalesProduct = dataBuilder.CreateProduct("Zero Sales", root, price: 25m);

        var customer = dataBuilder.CreateCustomer("buyer@example.com");
        var activeInvoice = dataBuilder.CreateInvoice("buyer@example.com", total: 600m, customer: customer);
        var activeOrder = dataBuilder.CreateOrder(activeInvoice, warehouse, status: OrderStatus.Completed);
        dataBuilder.CreateLineItem(activeOrder, topUnitProduct, quantity: 20, amount: 10m); // 20 units, $200 rev
        dataBuilder.CreateLineItem(activeOrder, topRevenueProduct, quantity: 2, amount: 200m); // 2 units, $400 rev

        var cancelledInvoice = dataBuilder.CreateInvoice("cancel@example.com", total: 5000m, customer: customer);
        var cancelledOrder = dataBuilder.CreateOrder(cancelledInvoice, warehouse, status: OrderStatus.Cancelled);
        dataBuilder.CreateLineItem(cancelledOrder, cancelledOnlyProduct, quantity: 10, amount: 500m);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var runContext = new ProductFeedRunContext
        {
            Feed = CreateFeed(),
            Options = new ProductFeedOptions(),
            GeneratedAtUtc = DateTime.UtcNow
        };

        var bestSellers = new ProductFeedBestSellersResolver(_scopeProvider);
        var salesRank = new ProductFeedSalesRankResolver(_scopeProvider);

        await bestSellers.PreloadAsync(runContext, [new Dictionary<string, string> { ["days"] = "30" }]);
        // Both resolvers share the cached ProductFeedSalesSnapshot inside runContext.State
        runContext.GetState<object>("sales-snapshot:30").ShouldNotBeNull();

        // Top 1 by units -> topUnitProduct
        var topByUnits = await bestSellers.ResolveAsync(
            CreateContext(topUnitProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["metric"] = "units", ["topCount"] = "1" });
        topByUnits.ShouldBe("best_seller");

        var secondByUnits = await bestSellers.ResolveAsync(
            CreateContext(topRevenueProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["metric"] = "units", ["topCount"] = "1", ["otherLabel"] = "regular" });
        secondByUnits.ShouldBe("regular");

        // Top 1 by revenue -> topRevenueProduct
        var topByRevenue = await bestSellers.ResolveAsync(
            CreateContext(topRevenueProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["metric"] = "revenue", ["topCount"] = "1" });
        topByRevenue.ShouldBe("best_seller");

        // Cancelled orders are excluded
        var cancelledResult = await bestSellers.ResolveAsync(
            CreateContext(cancelledOnlyProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["topCount"] = "5" });
        cancelledResult.ShouldBeNull();

        // Zero-sales product returns null (or tiered "no_sales")
        var noSalesTiered = await bestSellers.ResolveAsync(
            CreateContext(noSalesProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["tiered"] = "true" });
        noSalesTiered.ShouldBe("no_sales");

        // Sales rank resolver (units default, rank mode, and revenue mode)
        (await salesRank.ResolveAsync(
            CreateContext(topUnitProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30" }))
            .ShouldBe("20");

        (await salesRank.ResolveAsync(
            CreateContext(topUnitProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["mode"] = "rank", ["metric"] = "units" }))
            .ShouldBe("1");

        (await salesRank.ResolveAsync(
            CreateContext(topRevenueProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["mode"] = "rank", ["metric"] = "revenue" }))
            .ShouldBe("1");

        (await salesRank.ResolveAsync(
            CreateContext(topRevenueProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30", ["mode"] = "revenue" }))
            .ShouldBe("400.00");

        (await salesRank.ResolveAsync(
            CreateContext(noSalesProduct, root, runContext),
            new Dictionary<string, string> { ["days"] = "30" }))
            .ShouldBeNull();
    }

    [Theory]
    [InlineData(100, "40%", "medium_margin")]
    [InlineData(null, "50%", "high_margin")]
    public async Task MarginTierResolver_UsesThePriceWithoutTaxWhenTheFeedKnowsIt(int? netPrice, string percent, string tier)
    {
        var root = new ProductRoot { Id = Guid.NewGuid(), RootName = "Kettle" };
        var context = CreateContext(new Product { Id = Guid.NewGuid(), ProductRoot = root, Price = 120m, CostOfGoods = 60m }, root);
        context.Price = new ProductFeedResolvedPrice
        {
            UnitPrice = 120m, UnitPriceInStoreCurrency = 120m, NetUnitPriceInStoreCurrency = netPrice, PricesIncludeTax = true
        };

        var resolver = new ProductFeedMarginTierResolver();
        (await resolver.ResolveAsync(context, new Dictionary<string, string> { ["mode"] = "percent" })).ShouldBe(percent);
        (await resolver.ResolveAsync(context, new Dictionary<string, string>())).ShouldBe(tier);
    }

    [Fact]
    public async Task MarginTierPriceTierAndDiscountPercentResolvers_ComputeAccurateBuckets()
    {
        var root = new ProductRoot { Id = Guid.NewGuid(), RootName = "Jacket" };
        var product = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = root.Id,
            ProductRoot = root,
            Price = 75m,
            PreviousPrice = 100m,
            OnSale = true,
            CostOfGoods = 30m // (75 - 30) / 75 = 60% margin
        };
        var ctx = CreateContext(product, root);

        var marginResolver = new ProductFeedMarginTierResolver();
        (await marginResolver.ResolveAsync(ctx, new Dictionary<string, string>())).ShouldBe("high_margin");
        (await marginResolver.ResolveAsync(ctx, new Dictionary<string, string> { ["mode"] = "percent" })).ShouldBe("60%");

        var priceTierResolver = new ProductFeedPriceTierResolver();
        (await priceTierResolver.ResolveAsync(ctx, new Dictionary<string, string>()))
            .ShouldBe("mid_range");
        (await priceTierResolver.ResolveAsync(ctx, new Dictionary<string, string>
        {
            ["lowMax"] = "50",
            ["midMax"] = "100",
            ["midLabel"] = "$50-$100"
        }))
            .ShouldBe("$50-$100");

        var discountResolver = new ProductFeedDiscountPercentResolver();
        (await discountResolver.ResolveAsync(ctx, new Dictionary<string, string>())).ShouldBe("25%");
        (await discountResolver.ResolveAsync(ctx, new Dictionary<string, string> { ["mode"] = "bucket" })).ShouldBe("25_to_50_off");
        (await discountResolver.ResolveAsync(ctx, new Dictionary<string, string> { ["minPercent"] = "30" })).ShouldBeNull();
    }

    [Fact]
    public async Task StockLevelAndStockStatusResolvers_RespectReorderPointLowStockThresholdAndCountryScope()
    {
        var usWarehouse = new Warehouse { Id = Guid.NewGuid(), Name = "US" };
        usWarehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        var ukWarehouse = new Warehouse { Id = Guid.NewGuid(), Name = "UK" };
        ukWarehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false }]);

        var root = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Mug",
            ProductRootWarehouses =
            [
                new ProductRootWarehouse { WarehouseId = usWarehouse.Id, Warehouse = usWarehouse, PriorityOrder = 1 },
                new ProductRootWarehouse { WarehouseId = ukWarehouse.Id, Warehouse = ukWarehouse, PriorityOrder = 2 }
            ]
        };

        var product = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = root.Id,
            ProductRoot = root,
            ProductWarehouses =
            [
                new ProductWarehouse { WarehouseId = usWarehouse.Id, TrackStock = true, Stock = 8, ReservedStock = 5, ReorderPoint = null }, // 3 sellable (<= LowStockThreshold 5)
                new ProductWarehouse { WarehouseId = ukWarehouse.Id, TrackStock = true, Stock = 0, ReservedStock = 0 } // 0 sellable in GB
            ]
        };

        var usRun = new ProductFeedRunContext { Feed = CreateFeed("US"), Options = new ProductFeedOptions { ScopeStockToTargetCountry = true }, LowStockThreshold = 5 };
        var gbRun = new ProductFeedRunContext { Feed = CreateFeed("GB"), Options = new ProductFeedOptions { ScopeStockToTargetCountry = true }, LowStockThreshold = 5 };

        var stockLevel = new ProductFeedStockLevelResolver();
        var stockStatus = new ProductFeedStockStatusResolver();

        (await stockLevel.ResolveAsync(CreateContext(product, root, usRun), new Dictionary<string, string>())).ShouldBe("low_stock");
        (await stockLevel.ResolveAsync(CreateContext(product, root, usRun), new Dictionary<string, string> { ["mode"] = "quantity" })).ShouldBe("3");
        (await stockStatus.ResolveAsync(CreateContext(product, root, usRun), new Dictionary<string, string>())).ShouldBe("in_stock");

        (await stockLevel.ResolveAsync(CreateContext(product, root, gbRun), new Dictionary<string, string>())).ShouldBe("out_of_stock");
        (await stockStatus.ResolveAsync(CreateContext(product, root, gbRun), new Dictionary<string, string>())).ShouldBe("out_of_stock");
    }

    [Fact]
    public async Task NewArrivalHighlightsExtendedDataFilterVariantAndShippingWeightResolvers_ReturnExpectedValues()
    {
        var colorOptionId = Guid.NewGuid();
        var colorValueId = Guid.NewGuid();
        var filterGroup = new ProductFilterGroup { Id = Guid.NewGuid(), Name = "Material" };
        var cottonFilter = new ProductFilter { Id = Guid.NewGuid(), Name = "Organic Cotton", ParentGroup = filterGroup, ProductFilterGroupId = filterGroup.Id };

        var root = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Eco Shirt",
            DefaultPackageConfigurations = [new ProductPackage { Weight = 1.5m }],
            ProductOptions =
            [
                new ProductOption
                {
                    Id = colorOptionId,
                    Name = "Color",
                    IsVariant = true,
                    ProductOptionValues = [new ProductOptionValue { Id = colorValueId, Name = "Sage" }]
                }
            ]
        };

        // Simulate System.Text.Json deserialized JsonElement inside ExtendedData!
        using var jsonDoc = JsonDocument.Parse("""{"fabric_grade":"Premium A+","highlights":["Breathable weave","Pre-shrunk fit"]}""");
        root.ExtendedData["fabric_grade"] = jsonDoc.RootElement.GetProperty("fabric_grade").Clone();
        root.ExtendedData["highlights"] = jsonDoc.RootElement.GetProperty("highlights").Clone();

        var product = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = root.Id,
            ProductRoot = root,
            DateCreated = DateTime.UtcNow.AddDays(-5),
            VariantOptionsKey = colorValueId.ToString(),
            Filters = [cottonFilter]
        };

        var ctx = CreateContext(product, root);

        // New arrival
        var newArrival = new ProductFeedNewArrivalResolver();
        (await newArrival.ResolveAsync(ctx, new Dictionary<string, string> { ["days"] = "30" })).ShouldBe("new_arrival");
        (await newArrival.ResolveAsync(ctx, new Dictionary<string, string> { ["days"] = "2", ["otherLabel"] = "catalog" })).ShouldBe("catalog");

        // Product highlights
        var highlights = new ProductFeedHighlightsResolver();
        var resolvedHighlights = await highlights.ResolveAsync(ctx, new Dictionary<string, string> { ["key"] = "highlights" });
        resolvedHighlights.ShouldBe("Breathable weave\nPre-shrunk fit");

        // Extended data (JsonElement unwrapped safely!)
        var extendedData = new ProductFeedExtendedDataResolver();
        (await extendedData.ResolveAsync(ctx, new Dictionary<string, string> { ["key"] = "fabric_grade" }))
            .ShouldBe("Premium A+");

        // Product filter
        var filterResolver = new ProductFeedFilterValueResolver();
        (await filterResolver.ResolveAsync(ctx, new Dictionary<string, string> { ["group"] = "Material" }))
            .ShouldBe("Organic Cotton");

        // Variant option
        var variantOption = new ProductFeedVariantOptionResolver();
        (await variantOption.ResolveAsync(ctx, new Dictionary<string, string> { ["option"] = "Color" }))
            .ShouldBe("Sage");

        // Shipping weight with unit conversion
        var weightResolver = new ProductFeedShippingWeightResolver();
        (await weightResolver.ResolveAsync(ctx, new Dictionary<string, string> { ["unit"] = "g" }))
            .ShouldBe("1500 g");
    }

    [Fact]
    public async Task OnSaleCollectionsAndNativeCommercePreloadResolvers_WorkCorrectly()
    {
        var root = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Sneaker",
            Collections =
            [
                new ProductCollection { Id = Guid.NewGuid(), Name = "Running" },
                new ProductCollection { Id = Guid.NewGuid(), Name = "New Season" },
                new ProductCollection { Id = Guid.NewGuid(), Name = "Bestsellers" }
            ]
        };

        var product = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = root.Id,
            ProductRoot = root,
            OnSale = true,
            Price = 80m,
            PreviousPrice = 100m
        };

        var ctx = CreateContext(product, root);

        var onSale = new ProductFeedOnSaleResolver();
        (await onSale.ResolveAsync(ctx, new Dictionary<string, string> { ["trueValue"] = "promo_active" }))
            .ShouldBe("promo_active");

        var collections = new ProductFeedCollectionsResolver();
        (await collections.ResolveAsync(ctx, new Dictionary<string, string> { ["separator"] = " | ", ["max"] = "2" }))
            .ShouldBe("Bestsellers | New Season");
        (await collections.ResolveAsync(ctx, new Dictionary<string, string> { ["firstOnly"] = "true" }))
            .ShouldBe("Bestsellers");

        // Native commerce preloads UCP check once per run
        var protocolManagerMock = new Mock<ICommerceProtocolManager>();
        protocolManagerMock.Setup(x => x.GetAdaptersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        protocolManagerMock.Setup(x => x.IsProtocolSupported("ucp")).Returns(true);

        var nativeCommerce = new ProductFeedNativeCommerceResolver(protocolManagerMock.Object);
        var runContext = new ProductFeedRunContext { Feed = CreateFeed(), Options = new ProductFeedOptions() };
        await nativeCommerce.PreloadAsync(runContext, []);

        var val1 = await nativeCommerce.ResolveAsync(CreateContext(product, root, runContext), new Dictionary<string, string>());
        var val2 = await nativeCommerce.ResolveAsync(CreateContext(product, root, runContext), new Dictionary<string, string>());
        val1.ShouldBe("true");
        val2.ShouldBe("true");
        protocolManagerMock.Verify(x => x.GetAdaptersAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private static ProductFeed CreateFeed(string countryCode = "US") =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "Resolver Test Feed",
            Slug = "resolver-test",
            CountryCode = countryCode,
            CurrencyCode = "USD",
            LanguageCode = "en"
        };

    private static ProductFeedResolverContext CreateContext(
        Product product,
        ProductRoot root,
        ProductFeedRunContext? runContext = null) =>
        new()
        {
            Product = product,
            ProductRoot = root,
            Feed = runContext?.Feed ?? CreateFeed(),
            RunContext = runContext
        };
}
