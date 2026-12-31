using System.Xml.Linq;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

[Collection("Integration Tests")]
public class GoogleProductFeedGeneratorIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ServiceTestFixture _fixture;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;
    private readonly IExchangeRateCache _exchangeRateCache;
    private readonly IShippingOptionEligibilityService _shippingOptionEligibilityService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ICurrencyService _currencyService;
    private readonly IOptions<MerchelloSettings> _settings;

    public GoogleProductFeedGeneratorIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _scopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        _exchangeRateCache = fixture.GetService<IExchangeRateCache>();
        _shippingOptionEligibilityService = fixture.GetService<IShippingOptionEligibilityService>();
        _httpContextAccessor = fixture.GetService<IHttpContextAccessor>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _settings = fixture.GetService<IOptions<MerchelloSettings>>();
    }

    [Fact]
    public async Task GenerateAsync_IncludeTaxInPriceTrueForUs_UsesTaxInclusivePriceAndCallsTaxRateLookup()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var (_, feed) = await SeedProductScenarioAsync(
            countryCode: "US",
            includeTaxInPrice: true);

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);
        var price = GetGoogleElementValue(item, "price");

        price.ShouldBe("120.00 USD");
        taxServiceMock.Verify(
            x => x.GetApplicableRateAsync(It.IsAny<Guid>(), "US", null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GenerateAsync_IncludeTaxInPriceFalseForGb_UsesTaxExclusivePrice()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var (_, feed) = await SeedProductScenarioAsync(
            countryCode: "GB",
            includeTaxInPrice: false);

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);
        var price = GetGoogleElementValue(item, "price");

        price.ShouldBe("100.00 USD");
        taxServiceMock.Verify(
            x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GenerateAsync_NullIncludeTaxInPrice_FallsBackToCountryDefault()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var (_, usFeed) = await SeedProductScenarioAsync(
            countryCode: "US",
            includeTaxInPrice: null);

        var usResult = await generator.GenerateAsync(usFeed);
        var usPrice = GetGoogleElementValue(GetSingleItem(usResult.Xml), "price");
        usPrice.ShouldBe("100.00 USD");
        taxServiceMock.Verify(
            x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        taxServiceMock.Invocations.Clear();

        var gbFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "GB Feed",
            Slug = "gb-feed",
            IsEnabled = true,
            CountryCode = "GB",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = null
        };

        var gbResult = await generator.GenerateAsync(gbFeed);
        var gbPrice = GetGoogleElementValue(GetSingleItem(gbResult.Xml), "price");
        gbPrice.ShouldBe("120.00 USD");
        taxServiceMock.Verify(
            x => x.GetApplicableRateAsync(It.IsAny<Guid>(), "GB", null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GenerateAsync_DynamicLiveRateOption_EmitsShippingLabel()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                CreateRegisteredProvider("fedex", "FedEx", usesLiveRates: true)
            ]);

        var generator = CreateGenerator(taxServiceMock, shippingProviderManagerMock);
        var (_, feed) = await SeedProductScenarioAsync(
            countryCode: "US",
            includeTaxInPrice: false,
            addShippingOptions: (builder, warehouse) =>
            {
                var option = builder.CreateShippingOption("FedEx Ground", warehouse, fixedCost: 5m);
                option.ProviderKey = "fedex";
                option.ServiceType = "FEDEX_GROUND";
                option.FixedCost = null;
            });

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);
        var shippingLabel = GetGoogleElementValue(item, "shipping_label");

        shippingLabel.ShouldBe("FedEx Ground");
    }

    [Fact]
    public async Task GenerateAsync_AllowExternalCarrierShippingFalse_ExcludesDynamicProviderLabel()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                CreateRegisteredProvider("fedex", "FedEx", usesLiveRates: true)
            ]);

        var generator = CreateGenerator(taxServiceMock, shippingProviderManagerMock);
        var (_, feed) = await SeedProductScenarioAsync(
            countryCode: "US",
            includeTaxInPrice: false,
            allowExternalCarrierShipping: false,
            addShippingOptions: (builder, warehouse) =>
            {
                var option = builder.CreateShippingOption("FedEx Ground", warehouse, fixedCost: 5m);
                option.ProviderKey = "fedex";
                option.ServiceType = "FEDEX_GROUND";
                option.FixedCost = null;
            });

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);
        var shippingLabel = GetGoogleElementValue(item, "shipping_label");

        shippingLabel.ShouldBeNull();
    }

    [Fact]
    public async Task GenerateAsync_MultiVariantRootWithSingleEmittedVariant_StillEmitsItemGroupId()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("Grouped Variant Root", taxGroup);
        productRoot.RootUrl = "grouped-variant-root";
        productRoot.Description = "Grouped variant root description";

        var includedVariant = dataBuilder.CreateProduct("Grouped Variant A", productRoot, price: 100m, isDefault: true);
        includedVariant.Url = "https://test.example.com/products/grouped-variant-a";
        includedVariant.Images = ["https://cdn.example.com/products/grouped-variant-a.jpg"];

        var filteredOutVariant = dataBuilder.CreateProduct("Grouped Variant B", productRoot, price: 110m, isDefault: false);
        filteredOutVariant.Url = "https://test.example.com/products/grouped-variant-b";
        filteredOutVariant.Images = ["https://cdn.example.com/products/grouped-variant-b.jpg"];
        filteredOutVariant.RemoveFromFeed = true;

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(includedVariant, warehouse, stock: 25);
        dataBuilder.CreateProductWarehouse(filteredOutVariant, warehouse, stock: 25);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Grouped Variant Feed",
            Slug = $"grouped-variant-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false
        };

        var result = await generator.GenerateAsync(feed);
        var document = XDocument.Parse(result.Xml);
        var items = document.Descendants("item").ToList();

        items.Count.ShouldBe(1);
        var itemGroupId = GetGoogleElementValue(items.Single(), "item_group_id");
        itemGroupId.ShouldBe(productRoot.Id.ToString());
    }

    [Fact]
    public async Task GenerateAsync_TitleFallback_UsesRootNameDashVariantNameWhenNoExplicitTitle()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("T-Shirt Name", taxGroup);
        productRoot.RootUrl = "t-shirt-name";
        var product = dataBuilder.CreateProduct("A2", productRoot, price: 100m, isDefault: true);
        product.Url = "https://test.example.com/products/t-shirt-name-a2";
        product.Images = ["https://cdn.example.com/products/t-shirt-name-a2.jpg"];
        product.ShoppingFeedTitle = null;

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Title Fallback Feed",
            Slug = $"title-fallback-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        var title = GetGoogleElementValue(item, "title");
        title.ShouldBe("T-Shirt Name - A2");
    }

    [Fact]
    public async Task GenerateAsync_UnresolvedGuidImages_DoesNotEmitRawGuidImageLink()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var unresolvedMediaResolverMock = new Mock<IProductFeedMediaUrlResolver>();
        unresolvedMediaResolverMock
            .Setup(x => x.ResolveMediaUrl(It.IsAny<string?>()))
            .Returns((string? value) =>
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return null;
                }

                return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    value.StartsWith("/", StringComparison.Ordinal)
                    ? value
                    : null;
            });

        var generator = CreateGenerator(
            taxServiceMock,
            mediaUrlResolverMock: unresolvedMediaResolverMock);

        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("Image-less Root", taxGroup);
        productRoot.RootUrl = "image-less-root";
        var product = dataBuilder.CreateProduct("Image-less Variant", productRoot, price: 100m);
        product.Images = [Guid.NewGuid().ToString()];
        productRoot.RootImages = [Guid.NewGuid().ToString()];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Image-less Feed",
            Slug = $"image-less-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        GetGoogleElementValue(item, "image_link").ShouldBeNull();
        GetGoogleElementValues(item, "additional_image_link").Count.ShouldBe(0);
    }

    [Fact]
    public async Task GenerateAsync_ProductAndRootImages_UsesVariantMainAndAddsAdditionalImages()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var variantMainRef = Guid.NewGuid().ToString();
        var variantAltRef = Guid.NewGuid().ToString();
        var rootImageOneRef = Guid.NewGuid().ToString();
        var rootImageTwoRef = Guid.NewGuid().ToString();

        var mediaResolverMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaResolverMock
            .Setup(x => x.ResolveMediaUrl(It.IsAny<string?>()))
            .Returns((string? reference) => reference switch
            {
                var x when x == variantMainRef => "https://cdn.example.com/images/variant-main.jpg",
                var x when x == variantAltRef => "https://cdn.example.com/images/variant-alt.jpg",
                var x when x == rootImageOneRef => "https://cdn.example.com/images/root-1.jpg",
                var x when x == rootImageTwoRef => "https://cdn.example.com/images/root-2.jpg",
                _ => null
            });

        var generator = CreateGenerator(
            taxServiceMock,
            mediaUrlResolverMock: mediaResolverMock);

        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("Image Merge Root", taxGroup);
        productRoot.RootUrl = "image-merge-root";
        productRoot.RootImages = [rootImageOneRef, rootImageTwoRef];

        var product = dataBuilder.CreateProduct("Image Merge Variant", productRoot, price: 100m);
        product.Images = [variantMainRef, variantAltRef];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Image Merge Feed",
            Slug = $"image-merge-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        GetGoogleElementValue(item, "image_link").ShouldBe("https://cdn.example.com/images/variant-main.jpg");
        GetGoogleElementValues(item, "additional_image_link").ShouldBe(
        [
            "https://cdn.example.com/images/variant-alt.jpg",
            "https://cdn.example.com/images/root-1.jpg",
            "https://cdn.example.com/images/root-2.jpg"
        ]);
    }

    [Fact]
    public async Task GenerateAsync_TipTapDescription_UsesMarkupInsteadOfRawJson()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("TipTap Root", taxGroup);
        productRoot.RootUrl = "tiptap-root";
        productRoot.Description = JsonSerializer.Serialize(new
        {
            markup = "<p>Rendered <strong>HTML</strong> description.</p>",
            blocks = (object?)null
        });

        var product = dataBuilder.CreateProduct("TipTap Variant", productRoot, price: 100m);
        product.Url = "https://test.example.com/products/tiptap-variant";
        product.Images = ["https://cdn.example.com/images/tiptap-variant.jpg"];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "TipTap Feed",
            Slug = $"tiptap-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        // Google Shopping spec discourages HTML markup in descriptions, so StripHtmlFromDescription defaults to true.
        GetGoogleElementValue(item, "description")
            .ShouldBe("Rendered HTML description.");
    }

    [Fact]
    public async Task GenerateAsync_TipTapDescriptionWithStripHtmlDisabled_PreservesMarkupInsteadOfRawJson()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("TipTap Markup Root", taxGroup);
        productRoot.RootUrl = "tiptap-markup-root";
        productRoot.Description = JsonSerializer.Serialize(new
        {
            markup = "<p>Rendered <strong>HTML</strong> description.</p>",
            blocks = (object?)null
        });

        var product = dataBuilder.CreateProduct("TipTap Markup Variant", productRoot, price: 100m);
        product.Url = "https://test.example.com/products/tiptap-markup";
        product.Images = ["https://cdn.example.com/images/tiptap-markup.jpg"];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "TipTap Raw Markup Feed",
            Slug = $"tiptap-markup-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                StripHtmlFromDescription = false
            }, JsonOptions)
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        GetGoogleElementValue(item, "description")
            .ShouldBe("<p>Rendered <strong>HTML</strong> description.</p>");
    }

    [Fact]
    public async Task GenerateAsync_DimensionsAndWeight_EmitsSpecCompliantProductAndShippingDimensions()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        var productRoot = dataBuilder.CreateProductRoot("Weighted Widget", taxGroup);
        productRoot.RootUrl = "weighted-widget";
        productRoot.DefaultPackageConfigurations =
        [
            new ProductPackage
            {
                Weight = 2m, // 2 kg
                LengthCm = 30m,
                WidthCm = 20m,
                HeightCm = 10m
            }
        ];

        var product = dataBuilder.CreateProduct("Widget Standard", productRoot, price: 49.99m);
        product.Url = "https://test.example.com/products/weighted-widget";
        product.Images = ["https://cdn.example.com/images/widget.jpg"];
        product.ShoppingFeedWidth = "12 in";
        product.ShoppingFeedHeight = "8 in";

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Dimensions Feed",
            Slug = $"dims-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                IncludeShippingWeight = true,
                IncludeDimensions = true,
                WeightUnit = "kg",
                DimensionUnit = "cm"
            }, JsonOptions)
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        // Spec-compliant names: product_width & product_height (NOT legacy invalid width/height)
        GetGoogleElementValue(item, "width").ShouldBeNull();
        GetGoogleElementValue(item, "height").ShouldBeNull();
        GetGoogleElementValue(item, "product_width").ShouldBe("12 in");
        GetGoogleElementValue(item, "product_height").ShouldBe("8 in");
        GetGoogleElementValue(item, "shipping_weight").ShouldBe("2 kg");
        GetGoogleElementValue(item, "shipping_length").ShouldBe("30 cm");
        GetGoogleElementValue(item, "shipping_width").ShouldBe("20 cm");
        GetGoogleElementValue(item, "shipping_height").ShouldBe("10 cm");
    }

    [Fact]
    public async Task GenerateAsync_FlatRateShippingEnabled_EmitsStructuredShippingHandlingCutoffAndProductType()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([CreateRegisteredProvider("flat-rate", "Flat Rate", usesLiveRates: false)]);

        var shippingCostResolverMock = new Mock<IShippingCostResolver>();
        shippingCostResolverMock
            .Setup(x => x.GetTotalShippingCost(It.IsAny<ShippingOption>(), "GB", null, It.IsAny<decimal?>(), It.IsAny<string?>()))
            .Returns(10m);

        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync("GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        var generator = CreateGenerator(
            taxServiceMock,
            shippingProviderManagerMock,
            shippingCostResolver: shippingCostResolverMock.Object,
            taxProviderManager: taxProviderManagerMock.Object);

        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productType = dataBuilder.CreateProductType("Apparel");
        var collection = dataBuilder.CreateProductCollection("Winter Coats");
        var warehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false }]);

        var option = dataBuilder.CreateShippingOption("Standard Tracked", warehouse, fixedCost: 10m);
        option.ProviderKey = "flat-rate";
        option.DaysFrom = 2;
        option.DaysTo = 4;

        var productRoot = dataBuilder.CreateProductRoot("Winter Parka", taxGroup, productType);
        productRoot.RootUrl = "winter-parka";
        productRoot.Collections.Add(collection);

        var product = dataBuilder.CreateProduct("Parka Large", productRoot, price: 100m);
        product.Url = "https://test.example.com/products/winter-parka";
        product.Images = ["https://cdn.example.com/images/parka.jpg"];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "UK Shipping Feed",
            Slug = $"uk-shipping-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "GB",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = true,
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                IncludeShippingRates = true,
                IncludeTaxInShipping = true,
                DefaultMinHandlingDays = 1,
                DefaultMaxHandlingDays = 2,
                HandlingCutoffTime = "14:00",
                Google = new ProductFeedGoogleOptions
                {
                    IncludeProductType = true,
                    ReturnPolicyLabel = "uk_30_day_returns"
                }
            }, JsonOptions)
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);
        XNamespace g = "http://base.google.com/ns/1.0";

        GetGoogleElementValue(item, "product_type").ShouldBe("Apparel > Winter Coats");
        GetGoogleElementValue(item, "return_policy_label").ShouldBe("uk_30_day_returns");
        GetGoogleElementValue(item, "handling_cutoff_time").ShouldBe("14:00");

        var shipping = item.Element(g + "shipping");
        shipping.ShouldNotBeNull();
        shipping!.Element(g + "country").ShouldNotBeNull().Value.ShouldBe("GB");
        shipping.Element(g + "service").ShouldNotBeNull().Value.ShouldBe("Standard Tracked");
        shipping.Element(g + "price").ShouldNotBeNull().Value.ShouldBe("12.00 USD"); // 10 + 20% shipping tax
        shipping.Element(g + "min_handling_time").ShouldNotBeNull().Value.ShouldBe("1");
        shipping.Element(g + "max_handling_time").ShouldNotBeNull().Value.ShouldBe("2");
        shipping.Element(g + "min_transit_time").ShouldNotBeNull().Value.ShouldBe("2");
        shipping.Element(g + "max_transit_time").ShouldNotBeNull().Value.ShouldBe("4");
    }

    [Fact]
    public async Task GenerateAsync_CustomFieldOverrideStructuredDetailAndRepeatableHighlights_NoDuplicateSingleTags()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var generator = CreateGenerator(taxServiceMock);
        var (_, feed) = await SeedProductScenarioAsync(countryCode: "US", includeTaxInPrice: false);

        feed.CustomFieldsJson = JsonSerializer.Serialize(new List<ProductFeedCustomFieldConfig>
        {
            new()
            {
                Attribute = "brand",
                SourceType = "static",
                StaticValue = "Custom Override Brand"
            },
            new()
            {
                Attribute = "product_highlight",
                SourceType = "static",
                StaticValue = "Organic 100% cotton\nMachine washable\nEthically sourced"
            },
            new()
            {
                Attribute = "product_detail",
                SourceType = "static",
                StaticValue = "Materials:Fabric:Organic Cotton\nCare:Wash:Cold Gentle"
            }
        }, JsonOptions);

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);
        XNamespace g = "http://base.google.com/ns/1.0";

        // Overridden core attribute must appear ONLY ONCE with the override value
        GetGoogleElementValues(item, "brand").ShouldBe(["Custom Override Brand"]);

        // Repeatable highlights emit multiple tags
        GetGoogleElementValues(item, "product_highlight").ShouldBe(
        [
            "Organic 100% cotton",
            "Machine washable",
            "Ethically sourced"
        ]);

        // Structured nested product_detail elements
        var details = item.Elements(g + "product_detail").ToList();
        details.Count.ShouldBe(2);
        details[0].Element(g + "section_name").ShouldNotBeNull().Value.ShouldBe("Materials");
        details[0].Element(g + "attribute_name").ShouldNotBeNull().Value.ShouldBe("Fabric");
        details[0].Element(g + "attribute_value").ShouldNotBeNull().Value.ShouldBe("Organic Cotton");
        details[1].Element(g + "section_name").ShouldNotBeNull().Value.ShouldBe("Care");
        details[1].Element(g + "attribute_name").ShouldNotBeNull().Value.ShouldBe("Wash");
        details[1].Element(g + "attribute_value").ShouldNotBeNull().Value.ShouldBe("Cold Gentle");
    }

    [Fact]
    public async Task GenerateAsync_SelectionFilters_HonorsOutOfStockDigitalHiddenOnSaleAndPriceRange()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Main", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        // 1. Matching physical, visible, in-stock, on-sale, $40 product
        var matchingRoot = dataBuilder.CreateProductRoot("Matching Tee", taxGroup);
        matchingRoot.RootUrl = "matching-tee";
        var matching = dataBuilder.CreateProduct("Matching Variant", matchingRoot, price: 40m);
        matching.OnSale = true;
        matching.PreviousPrice = 60m;
        matching.Images = ["https://cdn.example.com/match.jpg"];
        dataBuilder.AddWarehouseToProductRoot(matchingRoot, warehouse);
        dataBuilder.CreateProductWarehouse(matching, warehouse, stock: 5);

        // 2. Out-of-stock product
        var oosRoot = dataBuilder.CreateProductRoot("OOS Tee", taxGroup);
        oosRoot.RootUrl = "oos-tee";
        var oos = dataBuilder.CreateProduct("OOS Variant", oosRoot, price: 40m);
        oos.OnSale = true;
        oos.PreviousPrice = 60m;
        oos.Images = ["https://cdn.example.com/oos.jpg"];
        dataBuilder.AddWarehouseToProductRoot(oosRoot, warehouse);
        dataBuilder.CreateProductWarehouse(oos, warehouse, stock: 0);

        // 3. Digital product
        var digitalRoot = dataBuilder.CreateProductRoot("Ebook", taxGroup);
        digitalRoot.RootUrl = "ebook";
        digitalRoot.IsDigitalProduct = true;
        var digital = dataBuilder.CreateProduct("PDF", digitalRoot, price: 40m);
        digital.OnSale = true;
        digital.PreviousPrice = 60m;
        digital.Images = ["https://cdn.example.com/pdf.jpg"];
        dataBuilder.AddWarehouseToProductRoot(digitalRoot, warehouse);
        dataBuilder.CreateProductWarehouse(digital, warehouse, stock: 100, trackStock: false);

        // 4. Hidden from search product
        var hiddenRoot = dataBuilder.CreateProductRoot("Hidden Item", taxGroup);
        hiddenRoot.RootUrl = "hidden-item";
        hiddenRoot.NoIndex = true;
        var hidden = dataBuilder.CreateProduct("Hidden Variant", hiddenRoot, price: 40m);
        hidden.OnSale = true;
        hidden.PreviousPrice = 60m;
        hidden.Images = ["https://cdn.example.com/hidden.jpg"];
        dataBuilder.AddWarehouseToProductRoot(hiddenRoot, warehouse);
        dataBuilder.CreateProductWarehouse(hidden, warehouse, stock: 10);

        // 5. Too expensive ($120 > maxPrice $80)
        var priceyRoot = dataBuilder.CreateProductRoot("Pricey Coat", taxGroup);
        priceyRoot.RootUrl = "pricey-coat";
        var pricey = dataBuilder.CreateProduct("Pricey Variant", priceyRoot, price: 120m);
        pricey.OnSale = true;
        pricey.PreviousPrice = 150m;
        pricey.Images = ["https://cdn.example.com/pricey.jpg"];
        dataBuilder.AddWarehouseToProductRoot(priceyRoot, warehouse);
        dataBuilder.CreateProductWarehouse(pricey, warehouse, stock: 10);

        // 6. Not on sale
        var regularRoot = dataBuilder.CreateProductRoot("Regular Tee", taxGroup);
        regularRoot.RootUrl = "regular-tee";
        var regular = dataBuilder.CreateProduct("Regular Variant", regularRoot, price: 40m);
        regular.OnSale = false;
        regular.Images = ["https://cdn.example.com/regular.jpg"];
        dataBuilder.AddWarehouseToProductRoot(regularRoot, warehouse);
        dataBuilder.CreateProductWarehouse(regular, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Filtered Sale Feed",
            Slug = $"filtered-sale-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            FilterConfigJson = JsonSerializer.Serialize(new ProductFeedFilterConfig
            {
                ExcludeOutOfStock = true,
                ExcludeDigitalProducts = true,
                ExcludeHiddenFromSearch = true,
                OnlyOnSale = true,
                MinPrice = 20m,
                MaxPrice = 80m
            }, JsonOptions)
        };

        var result = await generator.GenerateAsync(feed);
        result.ItemCount.ShouldBe(1);
        var item = GetSingleItem(result.Xml);
        GetGoogleElementValue(item, "id").ShouldBe(matching.Id.ToString());
        GetGoogleElementValue(item, "price").ShouldBe("60.00 USD");
        GetGoogleElementValue(item, "sale_price").ShouldBe("40.00 USD");
    }

    [Fact]
    public async Task GenerateAsync_SkuIdMpnUtmAndIdentifierExists_HonorsFeedOptions()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Main", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        var productRoot = dataBuilder.CreateProductRoot("Handmade Bowl", taxGroup);
        productRoot.RootUrl = "handmade-bowl";
        var product = dataBuilder.CreateProduct("Oak", productRoot, price: 35m);
        product.Sku = "BOWL-OAK-01";
        product.SupplierSku = null;
        product.Gtin = null;
        product.Url = "https://test.example.com/products/handmade-bowl?ref=home";
        product.Images = ["https://cdn.example.com/bowl.jpg"];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 5);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "SKU & UTM Feed",
            Slug = $"sku-utm-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                ProductIdSource = "sku",
                MpnSource = "none",
                FallbackBrandToStoreName = false,
                UtmSource = "google",
                UtmMedium = "shopping",
                UtmCampaign = "spring-2026",
                TitlePrefix = "Artisan",
                TitleSuffix = "Studio",
                Google = new ProductFeedGoogleOptions
                {
                    IdentifierExistsMode = "auto"
                }
            }, JsonOptions)
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        GetGoogleElementValue(item, "id").ShouldBe("BOWL-OAK-01");
        result.Items.Single().ItemId.ShouldBe("BOWL-OAK-01");
        result.Items.Single().ProductId.ShouldBe(product.Id);
        GetGoogleElementValue(item, "title").ShouldBe("Artisan Handmade Bowl - Oak Studio");
        GetGoogleElementValue(item, "mpn").ShouldBeNull();
        GetGoogleElementValue(item, "identifier_exists").ShouldBe("no");
        var link = GetGoogleElementValue(item, "link").ShouldNotBeNull();
        link.ShouldContain("ref=home");
        link.ShouldContain("utm_source=google");
        link.ShouldContain("utm_medium=shopping");
        link.ShouldContain("utm_campaign=spring-2026");
    }

    [Fact]
    public async Task GenerateAsync_ShippingRestrictionModeAllowList_OnlyEmitsAllowedShippingOption()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([CreateRegisteredProvider("flat-rate", "Flat Rate", usesLiveRates: false)]);

        var generator = CreateGenerator(taxServiceMock, shippingProviderManagerMock);
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Main", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        var blockedOption = dataBuilder.CreateShippingOption("A-Budget Mail", warehouse, fixedCost: 3m);
        blockedOption.ProviderKey = "flat-rate";
        var allowedOption = dataBuilder.CreateShippingOption("Z-Insured Freight", warehouse, fixedCost: 25m);
        allowedOption.ProviderKey = "flat-rate";

        var productRoot = dataBuilder.CreateProductRoot("Fragile Sculpture", taxGroup);
        productRoot.RootUrl = "fragile-sculpture";
        var product = dataBuilder.CreateProduct("Large", productRoot, price: 300m);
        product.Images = ["https://cdn.example.com/sculpture.jpg"];
        product.ShippingRestrictionMode = ShippingRestrictionMode.AllowList;
        product.AllowedShippingOptions.Add(allowedOption);

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 3);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Restricted Shipping Feed",
            Slug = $"restricted-ship-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false
        };

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);
        GetGoogleElementValue(item, "shipping_label").ShouldBe("Z-Insured Freight");
    }

    [Fact]
    public async Task GenerateAsync_CountryScopedStock_MarksOutOfStockWhenTargetCountryWarehouseHasZeroStock()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);

        var usWarehouse = dataBuilder.CreateWarehouse("US Warehouse", "US");
        usWarehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        var ukWarehouse = dataBuilder.CreateWarehouse("UK Warehouse", "GB");
        ukWarehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false }]);

        var productRoot = dataBuilder.CreateProductRoot("Regional Shoe", taxGroup);
        productRoot.RootUrl = "regional-shoe";
        var product = dataBuilder.CreateProduct("Size 10", productRoot, price: 90m);
        product.Images = ["https://cdn.example.com/shoe.jpg"];

        dataBuilder.AddWarehouseToProductRoot(productRoot, usWarehouse, priorityOrder: 1);
        dataBuilder.AddWarehouseToProductRoot(productRoot, ukWarehouse, priorityOrder: 2);
        dataBuilder.CreateProductWarehouse(product, usWarehouse, stock: 50);
        dataBuilder.CreateProductWarehouse(product, ukWarehouse, stock: 0);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var gbFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "GB Scoped Stock Feed",
            Slug = $"gb-stock-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "GB",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                ScopeStockToTargetCountry = true
            }, JsonOptions)
        };

        var result = await generator.GenerateAsync(gbFeed);
        var item = GetSingleItem(result.Xml);
        GetGoogleElementValue(item, "availability").ShouldBe("out_of_stock");
    }

    [Fact]
    public async Task GenerateAsync_CustomLabelResolver_UsesResolverValueAndPassesArgs()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var resolver = new CapturingResolver();
        var resolverRegistry = CreateResolverRegistry(resolver);
        var generator = CreateGenerator(taxServiceMock, resolverRegistry: resolverRegistry);

        var (product, feed) = await SeedProductScenarioAsync(
            countryCode: "US",
            includeTaxInPrice: false);

        feed.CustomLabelsJson = JsonSerializer.Serialize(
            new List<ProductFeedCustomLabelConfig>
            {
                new()
                {
                    Slot = 2,
                    SourceType = "resolver",
                    ResolverAlias = resolver.Alias,
                    Args = new Dictionary<string, string>
                    {
                        ["prefix"] = "VIP"
                    }
                }
            },
            JsonOptions);

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        GetGoogleElementValue(item, "custom_label_2").ShouldBe($"VIP:{product.Id}");
        resolver.LastProductId.ShouldBe(product.Id);
        resolver.LastArgs.ShouldNotBeNull();
        resolver.LastArgs!.Count.ShouldBe(1);
        resolver.LastArgs["prefix"].ShouldBe("VIP");
    }

    [Fact]
    public async Task GenerateAsync_CustomFieldResolverAliasMissing_AddsWarningAndSkipsElement()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var (_, feed) = await SeedProductScenarioAsync(
            countryCode: "US",
            includeTaxInPrice: false);

        feed.CustomFieldsJson = JsonSerializer.Serialize(
            new List<ProductFeedCustomFieldConfig>
            {
                new()
                {
                    Attribute = "material",
                    SourceType = "resolver",
                    ResolverAlias = "missing-resolver"
                }
            },
            JsonOptions);

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        GetGoogleElementValue(item, "material").ShouldBeNull();
        result.Warnings.ShouldContain("Resolver 'missing-resolver' was not found.");
    }

    [Fact]
    public async Task GenerateAsync_CustomFieldResolverReturnsWhitespace_SkipsElement()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var resolverRegistry = CreateResolverRegistry(new WhitespaceResolver());
        var generator = CreateGenerator(taxServiceMock, resolverRegistry: resolverRegistry);
        var (_, feed) = await SeedProductScenarioAsync(
            countryCode: "US",
            includeTaxInPrice: false);

        feed.CustomFieldsJson = JsonSerializer.Serialize(
            new List<ProductFeedCustomFieldConfig>
            {
                new()
                {
                    Attribute = "material",
                    SourceType = "resolver",
                    ResolverAlias = "whitespace"
                }
            },
            JsonOptions);

        var result = await generator.GenerateAsync(feed);
        var item = GetSingleItem(result.Xml);

        GetGoogleElementValue(item, "material").ShouldBeNull();
        result.Warnings.ShouldNotContain(x => x.Contains("Resolver 'whitespace' was not found.", StringComparison.Ordinal));
    }

    private GoogleProductFeedGenerator CreateGenerator(
        Mock<ITaxService> taxServiceMock,
        Mock<IShippingProviderManager>? shippingProviderManagerMock = null,
        IProductFeedResolverRegistry? resolverRegistry = null,
        Mock<IProductFeedMediaUrlResolver>? mediaUrlResolverMock = null,
        IShippingCostResolver? shippingCostResolver = null,
        ITaxProviderManager? taxProviderManager = null)
    {
        resolverRegistry ??= CreateResolverRegistry();

        if (mediaUrlResolverMock == null)
        {
            mediaUrlResolverMock = new Mock<IProductFeedMediaUrlResolver>();
            mediaUrlResolverMock
                .Setup(x => x.ResolveMediaUrl(It.IsAny<string?>()))
                .Returns((string? value) => value);
        }

        if (shippingProviderManagerMock == null)
        {
            shippingProviderManagerMock = new Mock<IShippingProviderManager>();
            shippingProviderManagerMock
                .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
        }

        return new GoogleProductFeedGenerator(
            _scopeProvider,
            _exchangeRateCache,
            taxServiceMock.Object,
            resolverRegistry,
            mediaUrlResolverMock.Object,
            _shippingOptionEligibilityService,
            shippingProviderManagerMock.Object,
            _httpContextAccessor,
            _currencyService,
            _settings,
            NullLogger<GoogleProductFeedGenerator>.Instance,
            shippingCostResolver: shippingCostResolver,
            taxProviderManager: taxProviderManager);
    }

    private async Task<(Product Product, ProductFeed Feed)> SeedProductScenarioAsync(
        string countryCode,
        bool? includeTaxInPrice,
        bool allowExternalCarrierShipping = true,
        Action<TestDataBuilder, Warehouse>? addShippingOptions = null)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", countryCode);
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = countryCode.ToUpperInvariant(),
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("Feed Product Root", taxGroup);
        productRoot.RootUrl = "feed-product-root";
        productRoot.Description = "Feed product description";
        productRoot.AllowExternalCarrierShipping = allowExternalCarrierShipping;

        var product = dataBuilder.CreateProduct("Feed Product", productRoot, price: 100m);
        product.Url = "https://test.example.com/products/feed-product";
        product.Images = ["https://cdn.example.com/products/feed-product.jpg"];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 25);

        addShippingOptions?.Invoke(dataBuilder, warehouse);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Test Feed",
            Slug = $"test-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = countryCode,
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = includeTaxInPrice
        };

        return (product, feed);
    }

    private static IProductFeedResolverRegistry CreateResolverRegistry(params IProductFeedValueResolver[] resolvers)
    {
        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock
            .Setup(x => x.GetResolvers())
            .Returns(resolvers);
        resolverRegistryMock
            .Setup(x => x.GetResolver(It.IsAny<string>()))
            .Returns((string alias) =>
                resolvers.FirstOrDefault(r => string.Equals(r.Alias, alias, StringComparison.OrdinalIgnoreCase)));

        return resolverRegistryMock.Object;
    }

    private static RegisteredShippingProvider CreateRegisteredProvider(
        string key,
        string displayName,
        bool usesLiveRates)
    {
        var providerMock = new Mock<IShippingProvider>();
        providerMock
            .SetupGet(x => x.Metadata)
            .Returns(new ShippingProviderMetadata
            {
                Key = key,
                DisplayName = displayName,
                SupportsRealTimeRates = usesLiveRates,
                ConfigCapabilities = new ProviderConfigCapabilities
                {
                    UsesLiveRates = usesLiveRates
                }
            });

        var configuration = new ShippingProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = key,
            DisplayName = displayName,
            IsEnabled = true
        };

        return new RegisteredShippingProvider(providerMock.Object, configuration);
    }

    private static XElement GetSingleItem(string xml)
    {
        var document = XDocument.Parse(xml);
        return document.Descendants("item").Single();
    }

    private static string? GetGoogleElementValue(XElement item, string name)
    {
        XNamespace g = "http://base.google.com/ns/1.0";
        return item.Element(g + name)?.Value;
    }

    private static List<string> GetGoogleElementValues(XElement item, string name)
    {
        XNamespace g = "http://base.google.com/ns/1.0";
        return item.Elements(g + name).Select(x => x.Value).ToList();
    }

    private class CapturingResolver : IProductFeedValueResolver
    {
        public string Alias => "capturing";
        public string Description => "Captures args for test assertions.";

        public Guid? LastProductId { get; private set; }
        public Dictionary<string, string>? LastArgs { get; private set; }

        public Task<string?> ResolveAsync(
            ProductFeedResolverContext context,
            IReadOnlyDictionary<string, string> args,
            CancellationToken cancellationToken = default)
        {
            LastProductId = context.Product.Id;
            LastArgs = args.ToDictionary(kv => kv.Key, kv => kv.Value);

            args.TryGetValue("prefix", out var prefix);
            return Task.FromResult<string?>($"{prefix}:{context.Product.Id}");
        }
    }

    [Fact]
    public async Task GenerateAsync_AutoDiscountEnabled_ZeroPriceProduct_DoesNotThrow()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("Zero Price Root", taxGroup);
        productRoot.RootUrl = "zero-price-root";
        productRoot.Description = "Free product with COGS";

        var product = dataBuilder.CreateProduct("Zero Price Variant", productRoot, price: 0m);
        product.Url = "https://test.example.com/products/zero-price";
        product.Images = ["https://cdn.example.com/products/zero-price.jpg"];
        product.CostOfGoods = 15m;

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Zero Price Feed",
            Slug = $"zero-price-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            AutoDiscountConfigJson = JsonSerializer.Serialize(new ProductFeedAutoDiscountConfig
            {
                IsEnabled = true,
                MinProfitMarginPercent = 20m,
                GoogleMerchantId = "test-merchant"
            }, JsonOptions)
        };

        // Should not throw DivideByZeroException
        var result = await generator.GenerateAsync(feed);
        result.ShouldNotBeNull();

        var item = GetSingleItem(result.Xml);

        // COGS and auto_pricing_min_price should NOT be emitted for zero-price products
        GetGoogleElementValue(item, "cost_of_goods_sold").ShouldBeNull();
        GetGoogleElementValue(item, "auto_pricing_min_price").ShouldBeNull();
    }

    [Fact]
    public async Task GenerateAsync_AutoDiscountEnabled_ValidCogsAndPrice_EmitsCogsAndMinPrice()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var generator = CreateGenerator(taxServiceMock);
        var dataBuilder = _fixture.CreateDataBuilder();

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        warehouse.SetServiceRegions(
        [
            new WarehouseServiceRegion
            {
                CountryCode = "US",
                IsExcluded = false
            }
        ]);

        var productRoot = dataBuilder.CreateProductRoot("COGS Product Root", taxGroup);
        productRoot.RootUrl = "cogs-product-root";
        productRoot.Description = "Product with valid COGS";

        var product = dataBuilder.CreateProduct("COGS Product", productRoot, price: 100m);
        product.Url = "https://test.example.com/products/cogs-product";
        product.Images = ["https://cdn.example.com/products/cogs-product.jpg"];
        product.CostOfGoods = 50m; // 50% ratio - within 5%-95% range

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "COGS Feed",
            Slug = $"cogs-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            AutoDiscountConfigJson = JsonSerializer.Serialize(new ProductFeedAutoDiscountConfig
            {
                IsEnabled = true,
                MinProfitMarginPercent = 20m,
                GoogleMerchantId = "test-merchant"
            }, JsonOptions)
        };

        var result = await generator.GenerateAsync(feed);
        result.ShouldNotBeNull();

        var item = GetSingleItem(result.Xml);
        GetGoogleElementValue(item, "cost_of_goods_sold").ShouldNotBeNull();
        GetGoogleElementValue(item, "auto_pricing_min_price").ShouldNotBeNull();
    }

    private class WhitespaceResolver : IProductFeedValueResolver
    {
        public string Alias => "whitespace";
        public string Description => "Returns whitespace.";

        public Task<string?> ResolveAsync(
            ProductFeedResolverContext context,
            IReadOnlyDictionary<string, string> args,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<string?>("   ");
        }
    }
}
