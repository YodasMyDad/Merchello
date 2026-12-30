using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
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
public class Phase16SocialProductFeedsTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly XNamespace GNs = "http://base.google.com/ns/1.0";

    private readonly ServiceTestFixture _fixture;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;
    private readonly IExchangeRateCache _exchangeRateCache;
    private readonly IShippingOptionEligibilityService _shippingOptionEligibilityService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ICurrencyService _currencyService;
    private readonly IOptions<MerchelloSettings> _settings;

    public Phase16SocialProductFeedsTests(ServiceTestFixture fixture)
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

    [Theory]
    [InlineData("meta", Constants.ProductFeedChannels.Meta)]
    [InlineData("facebook", Constants.ProductFeedChannels.Meta)]
    [InlineData("instagram", Constants.ProductFeedChannels.Meta)]
    [InlineData("facebook-commerce", Constants.ProductFeedChannels.Meta)]
    [InlineData("tiktok", Constants.ProductFeedChannels.TikTok)]
    [InlineData("tiktok-catalog", Constants.ProductFeedChannels.TikTok)]
    [InlineData("pinterest", Constants.ProductFeedChannels.Pinterest)]
    [InlineData("pinterest-catalog", Constants.ProductFeedChannels.Pinterest)]
    public void ChannelCatalog_NormalizesSocialAliasesAndExposesExpectedCapabilities(string input, string expected)
    {
        ProductFeedChannelCatalog.NormalizeChannel(input).ShouldBe(expected);
        ProductFeedChannelCatalog.IsSocialChannel(expected).ShouldBeTrue();

        var descriptor = ProductFeedChannelCatalog.GetChannel(expected);
        descriptor.ShouldNotBeNull();
        descriptor!.DefaultFormat.ShouldBe(Constants.ProductFeedFormats.Csv);
        descriptor.SupportsPromotions.ShouldBeFalse();
        descriptor.SupportsAutoDiscount.ShouldBeFalse();
        descriptor.SupportedFormats.Select(f => f.Alias).ShouldBe(["csv", "tsv", "xml"]);
        descriptor.AllowedCustomAttributes.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task MetaGenerator_CsvAndXml_EmitSpecCompliantFieldsPlainTextAndNeutralizeFormulaInjection()
    {
        var (_, variantA, variantB) = await SeedScenarioAsync(
            titlePrefix: "=SUM(1+1) Merino Hoodie",
            descriptionHtml: "<p>Soft <strong>merino wool</strong> hoodie &amp; cuffs.</p>");

        var generator = CreateGenerator();

        // 1. Meta CSV
        var csvFeed = CreateSocialFeed(Constants.ProductFeedChannels.Meta, Constants.ProductFeedFormats.Csv);
        csvFeed.CustomLabelsJson = JsonSerializer.Serialize(new List<ProductFeedCustomLabelConfig>
        {
            new() { Slot = 0, SourceType = "static", StaticValue = "best_seller" }
        }, JsonOptions);
        csvFeed.CustomFieldsJson = JsonSerializer.Serialize(new List<ProductFeedCustomFieldConfig>
        {
            new() { Attribute = "fb_product_category", SourceType = "static", StaticValue = "clothing > tops" }
        }, JsonOptions);

        var csvResult = await generator.GenerateAsync(csvFeed);
        csvResult.Format.ShouldBe(Constants.ProductFeedFormats.Csv);
        csvResult.ContentType.ShouldBe("text/csv; charset=utf-8");
        csvResult.FileExtension.ShouldBe("csv");
        csvResult.ItemCount.ShouldBe(2);

        var rows = ParseCsvRows(csvResult.Content);
        rows.Count.ShouldBe(3); // header + 2 variants
        var headers = rows[0];
        headers.ShouldContain("id");
        headers.ShouldNotContain("sku_id");
        headers.ShouldContain("inventory");
        headers.ShouldContain("fb_product_category");
        headers.ShouldContain("custom_label_0");

        var rowA = rows.Skip(1).Select(r => ToRowDictionary(headers, r)).Single(r => r["id"] == variantA.Id.ToString());
        // Formula injection neutralized with leading apostrophe
        rowA["title"].StartsWith("'=SUM(1+1)", StringComparison.Ordinal).ShouldBeTrue();
        rowA["description"].ShouldBe("Soft merino wool hoodie & cuffs.");
        rowA["availability"].ShouldBe("in stock");
        rowA["condition"].ShouldBe("new");
        rowA["price"].ShouldBe("120.00 USD");
        rowA["sale_price"].ShouldBe("95.00 USD");
        rowA["brand"].ShouldBe("Nordic Loom");
        rowA["inventory"].ShouldBe("15");
        rowA["fb_product_category"].ShouldBe("clothing > tops");
        rowA["custom_label_0"].ShouldBe("best_seller");
        rowA["link"].ShouldContain("utm_source=meta");

        var rowB = rows.Skip(1).Select(r => ToRowDictionary(headers, r)).Single(r => r["id"] == variantB.Id.ToString());
        rowB["availability"].ShouldBe("out of stock");
        rowB["inventory"].ShouldBe("0");

        // Validator confirms Meta CSV passes with 0 errors and produces previews
        var csvValidation = ValidateStream(csvResult.Content, csvFeed, csvResult.Items);
        csvValidation.ErrorCount.ShouldBe(0);
        csvValidation.ProductItemCount.ShouldBe(2);
        csvValidation.ProductPreviews.Count.ShouldBe(2);

        // 2. Meta RSS 2.0 XML
        var xmlFeed = CreateSocialFeed(Constants.ProductFeedChannels.Meta, Constants.ProductFeedFormats.Xml);
        var xmlResult = await generator.GenerateAsync(xmlFeed);
        xmlResult.ContentType.ShouldBe("application/xml; charset=utf-8");
        var doc = XDocument.Parse(xmlResult.Content);
        var items = doc.Descendants("item").ToList();
        items.Count.ShouldBe(2);
        var itemA = items.Single(x => x.Element(GNs + "id")?.Value == variantA.Id.ToString());
        itemA.Element(GNs + "availability").ShouldNotBeNull().Value.ShouldBe("in stock");
        itemA.Element(GNs + "inventory").ShouldNotBeNull().Value.ShouldBe("15");
        itemA.Element(GNs + "description").ShouldNotBeNull().Value.ShouldBe("Soft merino wool hoodie & cuffs.");

        var xmlValidation = ValidateStream(xmlResult.Content, xmlFeed, xmlResult.Items);
        xmlValidation.ErrorCount.ShouldBe(0);
    }

    [Fact]
    public async Task TikTokGenerator_EmitsSkuIdAndSpaceSeparatedAvailability_AndValidatorCatchesInvalidTikTokPayloads()
    {
        var (_, variantA, _) = await SeedScenarioAsync();
        var generator = CreateGenerator();

        var tsvFeed = CreateSocialFeed(Constants.ProductFeedChannels.TikTok, Constants.ProductFeedFormats.Tsv);
        var tsvResult = await generator.GenerateAsync(tsvFeed);

        tsvResult.Format.ShouldBe(Constants.ProductFeedFormats.Tsv);
        tsvResult.ContentType.ShouldBe("text/tab-separated-values; charset=utf-8");
        tsvResult.ItemCount.ShouldBe(2);

        var lines = tsvResult.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var headers = lines[0].TrimEnd('\r').Split('\t').ToList();
        // TikTok MUST use sku_id instead of id
        headers.ShouldContain("sku_id");
        headers.ShouldNotContain("id");
        headers.ShouldContain("inventory");

        var dataRows = lines.Skip(1).Select(l => ToRowDictionary(headers, l.TrimEnd('\r').Split('\t').ToList())).ToList();
        var rowA = dataRows.Single(r => r["sku_id"] == variantA.Id.ToString());
        rowA["availability"].ShouldBe("in stock");
        rowA["brand"].ShouldBe("Nordic Loom");
        rowA["condition"].ShouldBe("new");

        var validCheck = ValidateStream(tsvResult.Content, tsvFeed, tsvResult.Items);
        validCheck.ErrorCount.ShouldBe(0);

        // Negative validation test: TikTok payload missing brand and using underscore availability fails cleanly
        const string invalidTikTokCsv =
            "sku_id,title,description,availability,condition,price,link,image_link,brand\n" +
            "SKU-1,Sneaker,Clean shoe,in_stock,new,50.00 USD,https://example.com/p,https://example.com/i.jpg,\n";
        var invalidFeed = CreateSocialFeed(Constants.ProductFeedChannels.TikTok, Constants.ProductFeedFormats.Csv);
        var invalidResult = ValidateStream(invalidTikTokCsv, invalidFeed, []);
        invalidResult.Issues.ShouldContain(i => i.Code == "invalid_availability" && i.Severity == "error");
        invalidResult.Issues.ShouldContain(i => i.Code == "missing_required_field" && i.Field == "brand" && i.Severity == "error");
    }

    [Fact]
    public async Task PinterestGenerator_EmitsInventoryQuantityAndXml_AndValidatorRejectsZeroPriceAndHtmlDescription()
    {
        var (_, variantA, _) = await SeedScenarioAsync();
        var generator = CreateGenerator();

        var xmlFeed = CreateSocialFeed(Constants.ProductFeedChannels.Pinterest, Constants.ProductFeedFormats.Xml);
        var xmlResult = await generator.GenerateAsync(xmlFeed);

        xmlResult.ItemCount.ShouldBe(2);
        var doc = XDocument.Parse(xmlResult.Content);
        var itemA = doc.Descendants("item").Single(x => x.Element(GNs + "id")?.Value == variantA.Id.ToString());
        itemA.Element(GNs + "inventory_quantity").ShouldNotBeNull().Value.ShouldBe("15");
        itemA.Element(GNs + "availability").ShouldNotBeNull().Value.ShouldBe("in stock");
        itemA.Element(GNs + "description").ShouldNotBeNull().Value.ShouldNotContain("<p>");

        var validCheck = ValidateStream(xmlResult.Content, xmlFeed, xmlResult.Items);
        validCheck.ErrorCount.ShouldBe(0);

        // Negative validation test: Pinterest rejects 0.00 price and HTML tags in description
        const string invalidPinterestCsv =
            "id,title,description,link,image_link,price,availability\n" +
            "PIN-1,Poster,<p>Contains HTML</p>,https://example.com/p,https://example.com/i.jpg,0.00 USD,in stock\n";
        var invalidFeed = CreateSocialFeed(Constants.ProductFeedChannels.Pinterest, Constants.ProductFeedFormats.Csv);
        var invalidResult = ValidateStream(invalidPinterestCsv, invalidFeed, []);
        invalidResult.Issues.ShouldContain(i => i.Code == "invalid_price_zero" && i.Severity == "error");
        invalidResult.Issues.ShouldContain(i => i.Code == "html_in_description" && i.Severity == "error");
    }

    [Fact]
    public async Task ProductFeedService_EndToEndCreateRebuildValidateAndPublicFileDelivery_WorksForSocialChannelsAndRespectsStoreScope()
    {
        await SeedScenarioAsync();

        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeAContext = new StoreContext();
        storeAContext.SetStore(storeAId, "store-a", isDefaultStore: false, isMultiStoreActive: true);

        var feedServiceA = CreateProductFeedService(storeAContext);

        // Create a Meta CSV feed in Store A
        var createResult = await feedServiceA.CreateFeedAsync(new CreateProductFeedDto
        {
            Name = "Meta US Catalog",
            Slug = "meta-us-catalog",
            Channel = Constants.ProductFeedChannels.Meta,
            Format = Constants.ProductFeedFormats.Csv,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IsEnabled = true
        });
        createResult.Success.ShouldBeTrue(createResult.Messages.FirstOrDefault()?.Message);
        var created = createResult.ResultObject!;
        created.Channel.ShouldBe(Constants.ProductFeedChannels.Meta);
        created.Format.ShouldBe(Constants.ProductFeedFormats.Csv);
        created.SupportsPromotions.ShouldBeFalse();
        created.EndpointPath.EndsWith(".csv", StringComparison.Ordinal).ShouldBeTrue();

        // Rebuild and validate
        var rebuild = await feedServiceA.RebuildAsync(created.Id);
        rebuild.ShouldNotBeNull();
        rebuild.Success.ShouldBeTrue(rebuild.Error);
        rebuild.ProductItemCount.ShouldBe(2);

        var validation = await feedServiceA.ValidateAsync(created.Id, new ValidateProductFeedDto());
        validation.ShouldNotBeNull();
        validation.ErrorCount.ShouldBe(0);
        validation.ProductItemCount.ShouldBe(2);

        // Public file delivery works for Store A (.csv)
        var publicFile = await feedServiceA.GetFeedFileAsync(created.Slug, Constants.ProductFeedFormats.Csv);
        publicFile.ShouldNotBeNull();
        publicFile.ContentType.ShouldBe("text/csv; charset=utf-8");
        var csvText = !string.IsNullOrEmpty(publicFile.FilePath)
            ? await File.ReadAllTextAsync(publicFile.FilePath)
            : publicFile.InlineContent ?? string.Empty;
        csvText.ShouldContain("availability");
        csvText.ShouldContain("in stock");

        // Store B cannot list or read Store A's feed
        var storeBContext = new StoreContext();
        storeBContext.SetStore(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true);
        var feedServiceB = CreateProductFeedService(storeBContext);

        (await feedServiceB.GetFeedsAsync()).ShouldBeEmpty();
        (await feedServiceB.GetFeedAsync(created.Id)).ShouldBeNull();
    }

    private ProductFeedService CreateProductFeedService(IStoreContext? storeContext = null)
    {
        var googleGenMock = new Mock<IGoogleProductFeedGenerator>();
        var promoGenMock = new Mock<IGooglePromotionFeedGenerator>();
        var openAiGenMock = new Mock<IOpenAiProductFeedGenerator>();
        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(x => x.GetResolvers()).Returns([]);
        resolverRegistryMock.Setup(x => x.GetResolver(It.IsAny<string>())).Returns((IProductFeedValueResolver?)null);

        return new ProductFeedService(
            _scopeProvider,
            new ProductFeedFactory(),
            new SlugHelper(),
            googleGenMock.Object,
            promoGenMock.Object,
            resolverRegistryMock.Object,
            _fixture.CacheServiceMock.Object,
            NullLogger<ProductFeedService>.Instance,
            storeContext: storeContext,
            openAiProductFeedGenerator: openAiGenMock.Object,
            socialProductFeedGenerator: CreateGenerator());
    }

    private SocialProductFeedGenerator CreateGenerator()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(x => x.GetResolvers()).Returns([]);
        resolverRegistryMock.Setup(x => x.GetResolver(It.IsAny<string>())).Returns((IProductFeedValueResolver?)null);

        var mediaResolverMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? value) => value);

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([CreateRegisteredProvider("flat-rate", "Flat Rate", usesLiveRates: false)]);

        var shippingCostResolverMock = new Mock<IShippingCostResolver>();
        shippingCostResolverMock
            .Setup(x => x.GetTotalShippingCost(It.IsAny<ShippingOption>(), "US", null, It.IsAny<decimal?>(), It.IsAny<string?>()))
            .Returns(6.95m);

        return new SocialProductFeedGenerator(
            _scopeProvider,
            _exchangeRateCache,
            taxServiceMock.Object,
            resolverRegistryMock.Object,
            mediaResolverMock.Object,
            _shippingOptionEligibilityService,
            shippingProviderManagerMock.Object,
            _httpContextAccessor,
            _currencyService,
            _settings,
            NullLogger<SocialProductFeedGenerator>.Instance,
            shippingCostResolver: shippingCostResolverMock.Object);
    }

    private static ProductFeedValidationDto ValidateStream(
        string content,
        ProductFeed feed,
        List<ProductFeedGeneratedItem> items)
    {
        var result = new ProductFeedGenerationResult
        {
            Content = content,
            Format = feed.Format,
            ItemCount = items.Count,
            Items = items
        };
        return ProductFeedValidator.Validate(
            feed,
            result,
            promotionResult: null,
            requestedPreviewProductIds: items.Select(x => x.ProductId.ToString()).ToList(),
            maxIssues: 100);
    }

    private async Task<(ProductRoot Root, Product VariantA, Product VariantB)> SeedScenarioAsync(
        string titlePrefix = "Merino Hoodie",
        string descriptionHtml = "<p>Soft <strong>merino wool</strong> hoodie with ribbed cuffs.</p>")
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("US Warehouse", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        var shippingOption = dataBuilder.CreateShippingOption("Standard Ground", warehouse, fixedCost: 6.95m);
        shippingOption.ProviderKey = "flat-rate";

        var productRoot = dataBuilder.CreateProductRoot(titlePrefix, taxGroup);
        productRoot.RootUrl = "merino-hoodie";
        productRoot.Description = descriptionHtml;
        productRoot.GoogleShoppingFeedCategory = "Apparel & Accessories > Clothing > Shirts & Tops";
        productRoot.DefaultPackageConfigurations =
        [
            new ProductPackage { Weight = 0.65m, LengthCm = 35m, WidthCm = 25m, HeightCm = 8m }
        ];

        var variantA = dataBuilder.CreateProduct("Navy / M", productRoot, price: 95m, isDefault: true);
        variantA.OnSale = true;
        variantA.PreviousPrice = 120m;
        variantA.Sku = "HOODIE-NVY-M";
        variantA.ShoppingFeedBrand = "Nordic Loom";
        variantA.Url = "https://test.example.com/products/merino-hoodie-navy-m";
        variantA.Images = ["https://cdn.example.com/hoodie-navy.jpg"];

        var variantB = dataBuilder.CreateProduct("Forest / M", productRoot, price: 120m, isDefault: false);
        variantB.Sku = "HOODIE-FOR-M";
        variantB.ShoppingFeedBrand = "Nordic Loom";
        variantB.Url = "https://test.example.com/products/merino-hoodie-forest-m";
        variantB.Images = ["https://cdn.example.com/hoodie-forest.jpg"];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(variantA, warehouse, stock: 15);
        dataBuilder.CreateProductWarehouse(variantB, warehouse, stock: 0);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        return (productRoot, variantA, variantB);
    }

    private static ProductFeed CreateSocialFeed(string channel, string format) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = $"{channel} {format} Feed",
            Slug = $"{channel}-{format}-{Guid.NewGuid():N}",
            IsEnabled = true,
            Channel = channel,
            Format = format,
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = false,
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
            {
                IncludeShippingRates = true,
                IncludeShippingWeight = true,
                IncludeDimensions = true,
                IncludeInventoryQuantity = true,
                WeightUnit = "kg",
                DimensionUnit = "cm",
                UtmSource = channel
            }, JsonOptions)
        };

    private static RegisteredShippingProvider CreateRegisteredProvider(string key, string displayName, bool usesLiveRates)
    {
        var providerMock = new Mock<IShippingProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = key,
            DisplayName = displayName,
            SupportsRealTimeRates = usesLiveRates,
            ConfigCapabilities = new ProviderConfigCapabilities { UsesLiveRates = usesLiveRates }
        });

        var config = new ShippingProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = key,
            DisplayName = displayName,
            IsEnabled = true
        };

        return new RegisteredShippingProvider(providerMock.Object, config);
    }

    private static Dictionary<string, string> ToRowDictionary(List<string> headers, List<string> values)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headers.Count && i < values.Count; i++)
        {
            dict[headers[i]] = values[i];
        }

        return dict;
    }

    private static List<List<string>> ParseCsvRows(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                if (row.Count > 1 || !string.IsNullOrEmpty(row[0]))
                {
                    rows.Add(row);
                }

                row = [];
            }
            else
            {
                cell.Append(c);
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }

        return rows;
    }
}
