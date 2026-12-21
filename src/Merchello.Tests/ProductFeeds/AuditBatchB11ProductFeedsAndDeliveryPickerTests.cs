using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.ValueConverters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

[Collection("Integration Tests")]
public class AuditBatchB11ProductFeedsAndDeliveryPickerTests : IClassFixture<ServiceTestFixture>
{
    private static readonly XNamespace GoogleNs = "http://base.google.com/ns/1.0";
    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ServiceTestFixture _fixture;

    public AuditBatchB11ProductFeedsAndDeliveryPickerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S09_01_GrossPricingStore_DoesNotDoubleTaxFeedPricesShippingOrCogsFloor()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var wh = dataBuilder.CreateWarehouse("UK Warehouse", "GB");
        dataBuilder.AddServiceRegion(wh, "GB");
        dataBuilder.AddServiceRegion(wh, "US");
        dataBuilder.CreateShippingOption("Standard Delivery", wh, fixedCost: 12.00m);

        var taxGroup = dataBuilder.CreateTaxGroup("UK Standard VAT", 20m);
        var productType = dataBuilder.CreateProductType("Goods", "goods");
        var root = dataBuilder.CreateProductRoot("Gross Priced Kettle", taxGroup, productType);
        root.RootUrl = "/products/kettle";
        root.RootImages = ["https://shop.example.com/img/kettle.jpg"];
        var product = dataBuilder.CreateProduct("Default", root, price: 120.00m);
        product.Sku = "KET-120";
        product.CostOfGoods = 60.00m;
        dataBuilder.AddWarehouseToProductRoot(root, wh);
        dataBuilder.CreateProductWarehouse(product, wh, stock: 10, trackStock: true);
        await dataBuilder.SaveChangesAsync();

        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(taxGroup.Id, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(taxGroup.Id, "US", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync("GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));
        taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync("US", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());

        var grossSettings = new MerchelloSettings
        {
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB",
            HomeTaxCountryCode = "GB",
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            Store = new StoreSettings { Name = "UK Gross Shop", WebsiteUrl = "https://shop.example.com" }
        };

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings { Merchello = grossSettings });

        var mediaMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string>())).Returns<string>(v => v);

        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(r => r.GetResolvers()).Returns([]);

        var generator = new GoogleProductFeedGenerator(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IExchangeRateCache>(),
            taxServiceMock.Object,
            resolverRegistryMock.Object,
            mediaMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(grossSettings),
            NullLogger<GoogleProductFeedGenerator>.Instance,
            storeSettingsMock.Object,
            taxProviderManager: taxProviderManagerMock.Object);

        var optionsJson = JsonSerializer.Serialize(new ProductFeedOptions { IncludeShippingRates = true }, CamelJson);
        var autoDiscountJson = JsonSerializer.Serialize(new ProductFeedAutoDiscountConfig
        {
            IsEnabled = true,
            MinProfitMarginPercent = 20m
        }, CamelJson);

        // 1. GB Tax-Inclusive Feed: exact £120.00 gross price (not £144), £12.00 gross shipping (not £14.40),
        //    £60.00 net COGS, and auto_pricing_min_price = (60 + (100 - 60)*0.20) * 1.20 = 81.60 GBP
        var gbFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "UK Feed",
            Slug = "uk-feed",
            CountryCode = "GB",
            CurrencyCode = "GBP",
            LanguageCode = "en",
            IncludeTaxInPrice = true,
            OptionsJson = optionsJson,
            AutoDiscountConfigJson = autoDiscountJson
        };

        var gbResult = await generator.GenerateAsync(gbFeed);
        var gbDoc = XDocument.Parse(gbResult.Xml);
        var gbItem = gbDoc.Descendants("item").Single();

        gbItem.Element(GoogleNs + "price")!.Value.ShouldBe("120.00 GBP");
        gbItem.Element(GoogleNs + "cost_of_goods_sold")!.Value.ShouldBe("60.00 GBP");
        gbItem.Element(GoogleNs + "auto_pricing_min_price")!.Value.ShouldBe("81.60 GBP");
        gbItem.Element(GoogleNs + "shipping")!.Element(GoogleNs + "price")!.Value.ShouldBe("12.00 GBP");

        // 2. US Tax-Exclusive Feed with EnableCrossBorderDynamicVat = false (default fixed gross pricing):
        //    Home VAT is NOT stripped because checkout charges fixed gross £120 / £12 with 0% US destination tax.
        var usFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "US Fixed-Gross Feed",
            Slug = "us-fixed-gross-feed",
            CountryCode = "US",
            CurrencyCode = "GBP",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                IncludeShippingRates = true,
                IncludeTaxInShipping = false
            }, CamelJson)
        };

        var usFixedResult = await generator.GenerateAsync(usFeed);
        var usFixedDoc = XDocument.Parse(usFixedResult.Xml);
        var usFixedItem = usFixedDoc.Descendants("item").Single();

        usFixedItem.Element(GoogleNs + "price")!.Value.ShouldBe("120.00 GBP");
        usFixedItem.Element(GoogleNs + "shipping")!.Element(GoogleNs + "price")!.Value.ShouldBe("12.00 GBP");

        // 3. US Tax-Exclusive Feed with EnableCrossBorderDynamicVat = true:
        //    Home 20% UK VAT IS stripped: £120 gross -> £100.00 net; £12 gross shipping -> £10.00 net.
        grossSettings.EnableCrossBorderDynamicVat = true;

        var usDynamicResult = await generator.GenerateAsync(usFeed);
        var usDynamicDoc = XDocument.Parse(usDynamicResult.Xml);
        var usDynamicItem = usDynamicDoc.Descendants("item").Single();

        usDynamicItem.Element(GoogleNs + "price")!.Value.ShouldBe("100.00 GBP");
        usDynamicItem.Element(GoogleNs + "shipping")!.Element(GoogleNs + "price")!.Value.ShouldBe("10.00 GBP");
    }

    [Fact]
    public async Task S09_02_ProductFeedService_BindsFeedStoreScope_AndIsolatesPromotionsAndSalesSnapshot()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B EU",
            StoreKey = "store-b-eu",
            StoreCurrencyCode = "EUR"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var dataBuilder = _fixture.CreateDataBuilder();
        var wh = dataBuilder.CreateWarehouse("Global WH", "GB");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productType = dataBuilder.CreateProductType("Goods", "goods");
        var root = dataBuilder.CreateProductRoot("Shared Camera", taxGroup, productType);
        root.RootUrl = "/products/camera";
        root.RootImages = ["/img/cam.jpg"];
        var product = dataBuilder.CreateProduct("Camera Body", root, price: 200m);
        product.Sku = "CAM-1";
        dataBuilder.AddWarehouseToProductRoot(root, wh);
        dataBuilder.CreateProductWarehouse(product, wh, stock: 50, trackStock: true);

        // Store A has 50 units sold of CAM-1; Store B has 0 units sold
        var invA = dataBuilder.CreateInvoiceWithOrders();
        invA.StoreId = storeA.Id;
        var orderA = invA.Orders!.First();
        orderA.StoreId = storeA.Id;
        orderA.Status = OrderStatus.Completed;
        orderA.DateCreated = DateTime.UtcNow.AddDays(-1);
        var soldLine = dataBuilder.CreateLineItem(orderA, product, quantity: 50, amount: 200m);
        soldLine.AmountInStoreCurrency = 200m;

        // Store A discount vs Store B discount (both ShowInFeed = true)
        var promoA = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Store A Promo",
            Code = "PROMO-A",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddDays(-1),
            EndsAt = DateTime.UtcNow.AddDays(30),
            StoreId = storeA.Id,
            ShowInFeed = true,
            Status = DiscountStatus.Active
        };
        var promoB = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Store B Promo",
            Code = "PROMO-B",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            ValueType = DiscountValueType.Percentage,
            Value = 15m,
            StartsAt = DateTime.UtcNow.AddDays(-1),
            EndsAt = DateTime.UtcNow.AddDays(30),
            StoreId = storeB.Id,
            ShowInFeed = true,
            Status = DiscountStatus.Active
        };
        _fixture.DbContext.Discounts.AddRange(promoA, promoB);
        await dataBuilder.SaveChangesAsync();

        var feedB = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Store B Google Feed",
            Slug = "store-b-google",
            Channel = Constants.ProductFeedChannels.GoogleShopping,
            Format = Constants.ProductFeedFormats.Xml,
            CountryCode = "DE",
            CurrencyCode = "EUR",
            LanguageCode = "de",
            StoreId = storeB.Id,
            IsEnabled = true,
            CustomLabelsJson = JsonSerializer.Serialize(new List<ProductFeedCustomLabelConfig>
            {
                new() { Slot = 0, SourceType = "resolver", ResolverAlias = "sales-rank", Args = new Dictionary<string, string> { ["days"] = "30", ["mode"] = "units", ["zeroValue"] = "0" } }
            }, CamelJson)
        };
        _fixture.DbContext.ProductFeeds.Add(feedB);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Store settings service returns domain/currency keyed off ambient IStoreContext
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var isStoreB = storeContext.CurrentStoreId == storeB.Id;
                return new MerchelloStoreRuntimeSettings
                {
                    Merchello = new MerchelloSettings
                    {
                        StoreCurrencyCode = isStoreB ? "EUR" : "USD",
                        DefaultShippingCountry = isStoreB ? "DE" : "US",
                        Store = new StoreSettings
                        {
                            Name = isStoreB ? "Store B EU" : "Store A US",
                            WebsiteUrl = isStoreB ? "https://b.test" : "https://a.test"
                        }
                    }
                };
            });

        var mediaMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaMock.Setup(m => m.ResolveMediaUrl(It.IsAny<string>())).Returns<string>(v => v);

        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var salesRankResolver = new ProductFeedSalesRankResolver(efScopeProvider);
        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(r => r.GetResolvers()).Returns([salesRankResolver]);

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());

        var googleGen = new GoogleProductFeedGenerator(
            efScopeProvider,
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ITaxService>(),
            resolverRegistryMock.Object,
            mediaMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<GoogleProductFeedGenerator>.Instance,
            storeSettingsMock.Object,
            storeContext: storeContext);

        var promoGen = new GooglePromotionFeedGenerator(
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<GooglePromotionFeedGenerator>.Instance,
            storeSettingsMock.Object,
            _fixture.GetService<IExchangeRateCache>());

        var feedService = new ProductFeedService(
            efScopeProvider,
            new ProductFeedFactory(),
            new SlugHelper(),
            googleGen,
            promoGen,
            resolverRegistryMock.Object,
            _fixture.GetService<ICacheService>(),
            NullLogger<ProductFeedService>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreService);

        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-b11-{Guid.NewGuid():N}");
        feedService.FeedArtifactDirectory = tempDir;

        try
        {
            // Trigger RebuildAsync while admin is in All Stores scope
            using (storeContext.BeginAllStoresScope())
            {
                var rebuild = await feedService.RebuildAsync(feedB.Id);
                rebuild.ShouldNotBeNull();
                rebuild.Success.ShouldBeTrue();
            }

            var reloaded = await _fixture.DbContext.ProductFeeds.FindAsync(feedB.Id);
            reloaded.ShouldNotBeNull();
            reloaded.LastSuccessfulProductFeedXml.ShouldNotBeNull();

            // 1. Product link uses Store B's domain (https://b.test), NOT Store A's (https://a.test)
            reloaded.LastSuccessfulProductFeedXml.ShouldContain("https://b.test/products/camera");
            reloaded.LastSuccessfulProductFeedXml.ShouldNotContain("https://a.test");

            // 2. Promotions feed contains Store B's promo ONLY (no cross-store PROMO-A leakage)
            reloaded.LastSuccessfulPromotionsFeedXml.ShouldNotBeNull();
            reloaded.LastSuccessfulPromotionsFeedXml.ShouldContain("PROMO-B");
            reloaded.LastSuccessfulPromotionsFeedXml.ShouldNotContain("PROMO-A");

            // 3. Sales-rank snapshot on Store B sees 0 units sold (Store A's 50 units did NOT leak into Store B)
            var doc = XDocument.Parse(reloaded.LastSuccessfulProductFeedXml);
            var item = doc.Descendants("item").Single();
            var salesLabel = item.Element(GoogleNs + "custom_label_0")?.Value;
            salesLabel.ShouldBe("0");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task S09_03_ProductPickerValueConverter_UsesNoCache_AndFiltersUnpublishedAndCrossStoreVariants()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var productService = _fixture.GetService<IProductService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Picker Store B",
            StoreKey = "picker-store-b",
            StoreCurrencyCode = "GBP"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productType = dataBuilder.CreateProductType("Goods", "goods");

        // 1. Published variant assigned to Store B
        var rootAllowed = dataBuilder.CreateProductRoot("Store B Active Shirt", taxGroup, productType);
        rootAllowed.Status = ProductStatus.Active;
        var varAllowed = dataBuilder.CreateProduct("Medium", rootAllowed, 30m);
        varAllowed.Sku = "SHIRT-B";

        // 2. Unpublished / expired variant assigned to Store B
        var rootExpired = dataBuilder.CreateProductRoot("Expired Promo Shirt", taxGroup, productType);
        rootExpired.Status = ProductStatus.Active;
        rootExpired.UnpublishAtUtc = DateTime.UtcNow.AddHours(-2);
        var varExpired = dataBuilder.CreateProduct("Large", rootExpired, 20m);
        varExpired.Sku = "SHIRT-EXP";

        // 3. Published variant assigned ONLY to Store A (NOT in Store B allow-list)
        var rootStoreAOnly = dataBuilder.CreateProductRoot("Store A Exclusive Coat", taxGroup, productType);
        rootStoreAOnly.Status = ProductStatus.Active;
        var varStoreAOnly = dataBuilder.CreateProduct("Small", rootStoreAOnly, 99m);
        varStoreAOnly.Sku = "COAT-A";

        await dataBuilder.SaveChangesAsync();

        (await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [rootAllowed.Id, rootExpired.Id])).Success.ShouldBeTrue();

        var services = new ServiceCollection();
        services.AddScoped(_ => productService);
        services.AddScoped(_ => storeContext);
        services.AddScoped(_ => multiStoreService);
        await using var sp = services.BuildServiceProvider();

        var converter = new ProductPickerValueConverter(sp.GetRequiredService<IServiceScopeFactory>());
        var owner = new Mock<IPublishedElement>().Object;
        var propType = new Mock<IPublishedPropertyType>().Object;

        // Must never cache live Product entities at Element level
        converter.GetPropertyCacheLevel(propType).ShouldBe(PropertyCacheLevel.None);

        var inter = $"{varAllowed.Id},{varExpired.Id},{varStoreAOnly.Id}";

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            // Public delivery (preview: false): omits expired & Store A-only variants
            var deliveryPublic = converter.ConvertIntermediateToDeliveryApiObject(
                owner, propType, PropertyCacheLevel.None, inter, preview: false, expanding: false)
                .ShouldBeAssignableTo<IEnumerable<DeliveryApiProductDto>>()!
                .ToList();
            deliveryPublic.Select(d => d.Id).ShouldBe([varAllowed.Id]);

            var razorPublic = converter.ConvertIntermediateToObject(
                owner, propType, PropertyCacheLevel.None, inter, preview: false)
                .ShouldBeAssignableTo<IEnumerable<Product>>()!
                .ToList();
            razorPublic.Select(p => p.Id).ShouldBe([varAllowed.Id]);

            // Backoffice preview (preview: true): retains all picked items for editing
            var deliveryPreview = converter.ConvertIntermediateToDeliveryApiObject(
                owner, propType, PropertyCacheLevel.None, inter, preview: true, expanding: false)
                .ShouldBeAssignableTo<IEnumerable<DeliveryApiProductDto>>()!
                .ToList();
            deliveryPreview.Select(d => d.Id).ShouldBe([varAllowed.Id, varExpired.Id, varStoreAOnly.Id]);
        }
    }

    [Fact]
    public async Task S09_05_OpenAiProductFeedGenerator_NeutralizesCsvAndTsvFormulaInjection()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var wh = dataBuilder.CreateWarehouse("Main WH", "GB");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var productType = dataBuilder.CreateProductType("Goods", "goods");
        var root = dataBuilder.CreateProductRoot("=CMD|' /C calc'!A0", taxGroup, productType);
        root.Description = "@SUM(1+1)";
        root.RootUrl = "/products/formula";
        root.RootImages = ["https://shop.example.com/img/f.jpg"];
        var product = dataBuilder.CreateProduct("=CMD|' /C calc'!A0", root, price: 25.00m);
        product.Sku = "FRM-1";
        dataBuilder.AddWarehouseToProductRoot(root, wh);
        dataBuilder.CreateProductWarehouse(product, wh, stock: 5, trackStock: true);
        await dataBuilder.SaveChangesAsync();

        var mediaMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaMock.Setup(m => m.ResolveMediaUrl(It.IsAny<string>())).Returns<string>(v => v);

        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(r => r.GetResolvers()).Returns([]);
        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());

        var openAiGenerator = new OpenAiProductFeedGenerator(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ITaxService>(),
            resolverRegistryMock.Object,
            mediaMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = "GBP",
                DefaultShippingCountry = "GB",
                Store = new StoreSettings { Name = "OpenAI Shop", WebsiteUrl = "https://shop.example.com" }
            }),
            NullLogger<OpenAiProductFeedGenerator>.Instance);

        var customFieldsJson = JsonSerializer.Serialize(new List<ProductFeedCustomFieldConfig>
        {
            new() { Attribute = "custom_formula", SourceType = "static", StaticValue = "+HYPERLINK(\"https://evil.test\")" },
            new() { Attribute = "custom_negative", SourceType = "static", StaticValue = "-12.50" }
        }, CamelJson);
        var optionsJson = JsonSerializer.Serialize(new ProductFeedOptions
        {
            OpenAi = new ProductFeedOpenAiOptions { AllowCustomAttributes = true }
        }, CamelJson);

        // 1. CSV format
        var csvFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "OpenAI CSV",
            Slug = "openai-csv",
            Channel = Constants.ProductFeedChannels.OpenAi,
            Format = Constants.ProductFeedFormats.Csv,
            CountryCode = "GB",
            CurrencyCode = "GBP",
            LanguageCode = "en",
            OptionsJson = optionsJson,
            CustomFieldsJson = customFieldsJson
        };
        var csvResult = await openAiGenerator.GenerateAsync(csvFeed);
        csvResult.Content.ShouldContain("'=CMD|' /C calc'!A0");
        csvResult.Content.ShouldContain("'@SUM(1+1)");
        csvResult.Content.ShouldContain("'+HYPERLINK(\"\"https://evil.test\"\")");
        csvResult.Content.ShouldContain("25.00 GBP");
        csvResult.Content.ShouldContain(",-12.50");

        // 2. TSV format
        var tsvFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "OpenAI TSV",
            Slug = "openai-tsv",
            Channel = Constants.ProductFeedChannels.OpenAi,
            Format = Constants.ProductFeedFormats.Tsv,
            CountryCode = "GB",
            CurrencyCode = "GBP",
            LanguageCode = "en",
            OptionsJson = optionsJson,
            CustomFieldsJson = customFieldsJson
        };
        var tsvResult = await openAiGenerator.GenerateAsync(tsvFeed);
        tsvResult.Content.ShouldContain("\t'=CMD|' /C calc'!A0\t");
        tsvResult.Content.ShouldContain("\t'@SUM(1+1)\t");
        tsvResult.Content.ShouldContain("\t'+HYPERLINK(\"https://evil.test\")\t");
        tsvResult.Content.ShouldContain("\t-12.50");
    }

    [Fact]
    public async Task S09_08_ExplodeComponentsBundle_UsesComponentFloorStockInProductFeeds()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var wh = dataBuilder.CreateWarehouse("UK WH", "GB");
        dataBuilder.AddServiceRegion(wh, "GB");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var productType = dataBuilder.CreateProductType("Bundles", "bundles");

        var compRoot = dataBuilder.CreateProductRoot("Battery Cell", taxGroup, productType);
        compRoot.RootUrl = "/products/battery";
        compRoot.RootImages = ["https://shop.example.com/img/bat.jpg"];
        var compProduct = dataBuilder.CreateProduct("AA Cell", compRoot, price: 5m);
        compProduct.Sku = "BAT-AA";
        dataBuilder.AddWarehouseToProductRoot(compRoot, wh);
        var compStock = dataBuilder.CreateProductWarehouse(compProduct, wh, stock: 1, trackStock: true);

        var bundleRoot = dataBuilder.CreateProductRoot("Dual Battery Pack", taxGroup, productType);
        bundleRoot.RootUrl = "/products/battery-pack";
        bundleRoot.RootImages = ["https://shop.example.com/img/pack.jpg"];
        var bundleProduct = dataBuilder.CreateProduct("2-Pack", bundleRoot, price: 9m);
        bundleProduct.Sku = "BAT-2PK";
        bundleProduct.IsBundle = true;
        bundleProduct.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        dataBuilder.AddWarehouseToProductRoot(bundleRoot, wh);
        // Bundle's own warehouse row is untracked (standard for ExplodeComponents bundles)
        dataBuilder.CreateProductWarehouse(bundleProduct, wh, stock: 0, trackStock: false);

        _fixture.DbContext.ProductBundleComponents.Add(new ProductBundleComponent
        {
            Id = Guid.NewGuid(),
            BundleProductId = bundleProduct.Id,
            ComponentProductId = compProduct.Id,
            Quantity = 2,
            IsOptional = false,
            SortOrder = 0
        });
        await dataBuilder.SaveChangesAsync();

        var mediaMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaMock.Setup(m => m.ResolveMediaUrl(It.IsAny<string>())).Returns<string>(v => v);

        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(r => r.GetResolvers()).Returns([]);
        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());

        var openAiGenerator = new OpenAiProductFeedGenerator(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ITaxService>(),
            resolverRegistryMock.Object,
            mediaMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = "GBP",
                DefaultShippingCountry = "GB",
                Store = new StoreSettings { Name = "Bundle Shop", WebsiteUrl = "https://shop.example.com" }
            }),
            NullLogger<OpenAiProductFeedGenerator>.Instance);

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "OpenAI Bundle Feed",
            Slug = "openai-bundle",
            Channel = Constants.ProductFeedChannels.OpenAi,
            Format = Constants.ProductFeedFormats.Json,
            CountryCode = "GB",
            CurrencyCode = "GBP",
            LanguageCode = "en",
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                IncludeInventoryQuantity = true,
                ProductIdSource = "sku"
            }, CamelJson)
        };

        // 1. Component has stock 1, bundle needs 2 -> floor(1 / 2) = 0 -> out_of_stock, inventory_quantity = 0
        var outOfStockRes = await openAiGenerator.GenerateAsync(feed);
        using (var doc1 = JsonDocument.Parse(outOfStockRes.Content))
        {
            var bundleRow = doc1.RootElement.EnumerateArray().Single(e => e.GetProperty("item_id").GetString() == "BAT-2PK");
            bundleRow.GetProperty("availability").GetString().ShouldBe("out_of_stock");
            bundleRow.GetProperty("inventory_quantity").GetInt32().ShouldBe(0);
        }

        // 2. Increase component stock to 7 -> floor(7 / 2) = 3 -> in_stock, inventory_quantity = 3
        compStock.Stock = 7;
        await _fixture.DbContext.SaveChangesAsync();

        var inStockRes = await openAiGenerator.GenerateAsync(feed);
        using (var doc2 = JsonDocument.Parse(inStockRes.Content))
        {
            var bundleRow = doc2.RootElement.EnumerateArray().Single(e => e.GetProperty("item_id").GetString() == "BAT-2PK");
            bundleRow.GetProperty("availability").GetString().ShouldBe("in_stock");
            bundleRow.GetProperty("inventory_quantity").GetInt32().ShouldBe(3);
        }
    }
}
