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
public class OpenAiProductFeedGeneratorIntegrationTests : IClassFixture<ServiceTestFixture>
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

    public OpenAiProductFeedGeneratorIntegrationTests(ServiceTestFixture fixture)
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
    public async Task GenerateAsync_JsonlFormat_EmitsAllOpenAi2026CoreGeoVariantShippingPolicyAndAdsMetadataFields()
    {
        var (productRoot, variantA, _) = await SeedMultiVariantScenarioAsync();

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([CreateRegisteredProvider("flat-rate", "Flat Rate", usesLiveRates: false)]);

        var shippingCostResolverMock = new Mock<IShippingCostResolver>();
        shippingCostResolverMock
            .Setup(x => x.GetTotalShippingCost(It.IsAny<ShippingOption>(), "US", null, It.IsAny<decimal?>(), It.IsAny<string?>()))
            .Returns(7.50m);

        var generator = CreateGenerator(
            shippingProviderManagerMock: shippingProviderManagerMock,
            shippingCostResolver: shippingCostResolverMock.Object);

        var feed = CreateOpenAiFeed(Constants.ProductFeedFormats.Jsonl);
        feed.CustomLabelsJson = JsonSerializer.Serialize(new List<ProductFeedCustomLabelConfig>
        {
            new() { Slot = 0, Key = "campaign_tier", SourceType = "static", StaticValue = "hero_sku" },
            new() { Slot = 1, Key = null, SourceType = "static", StaticValue = "q4_push" }
        }, JsonOptions);
        feed.CustomFieldsJson = JsonSerializer.Serialize(new List<ProductFeedCustomFieldConfig>
        {
            new() { Attribute = "material", SourceType = "static", StaticValue = "Organic Cotton" },
            new() { Attribute = "sustainability_badge", SourceType = "static", StaticValue = "B-Corp" }
        }, JsonOptions);

        var result = await generator.GenerateAsync(feed);

        result.Format.ShouldBe(Constants.ProductFeedFormats.Jsonl);
        result.ContentType.ShouldBe("application/x-ndjson; charset=utf-8");
        result.FileExtension.ShouldBe("jsonl");
        result.ItemCount.ShouldBe(2);

        var lines = result.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2);

        // Keyset ordering sorts by Product.Id, so locate variantA deterministically
        var variantALine = lines.Single(l => l.Contains(variantA.Id.ToString(), StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(variantALine);
        var first = doc.RootElement;

        // 9 core required fields
        first.GetProperty("item_id").GetString().ShouldBe(variantA.Id.ToString());
        first.GetProperty("title").GetString().ShouldBe("Merino Hoodie - Navy / M");
        // HTML is ALWAYS stripped in OpenAI feeds
        first.GetProperty("description").GetString().ShouldBe("Soft merino wool hoodie with ribbed cuffs.");
        first.GetProperty("url").GetString().ShouldBe("https://test.example.com/products/merino-hoodie-navy-m?utm_source=chatgpt");
        first.GetProperty("brand").GetString().ShouldBe("Nordic Loom");
        first.GetProperty("seller_name").GetString().ShouldBe("Acme Outfitters");
        first.GetProperty("image_url").GetString().ShouldBe("https://cdn.example.com/hoodie-navy.jpg");
        first.GetProperty("availability").GetString().ShouldBe("in_stock");
        first.GetProperty("price").GetString().ShouldBe("120.00 USD");
        first.GetProperty("sale_price").GetString().ShouldBe("95.00 USD");

        // Geo required fields
        first.GetProperty("store_country").GetString().ShouldBe("US");
        var targetCountries = first.GetProperty("target_countries").EnumerateArray().Select(x => x.GetString()).ToList();
        targetCountries.ShouldBe(["US", "CA"]);

        // Multi-variant fields
        first.GetProperty("group_id").GetString().ShouldBe(productRoot.Id.ToString());
        first.GetProperty("listing_has_variations").GetBoolean().ShouldBeTrue();
        var variantDict = first.GetProperty("variant_dict");
        variantDict.GetProperty("color").GetString().ShouldBe("Navy");
        variantDict.GetProperty("size").GetString().ShouldBe("M");

        // Control flags
        first.GetProperty("is_eligible_search").GetBoolean().ShouldBeTrue();
        first.GetProperty("is_eligible_checkout").GetBoolean().ShouldBeTrue();
        first.GetProperty("is_ads_eligible").GetBoolean().ShouldBeTrue();

        // Inventory, physical specs & shipping
        first.GetProperty("inventory_quantity").GetInt32().ShouldBe(15);
        first.GetProperty("weight").GetDecimal().ShouldBe(0.65m);
        first.GetProperty("item_weight_unit").GetString().ShouldBe("kg");
        first.GetProperty("dimensions").GetProperty("length").GetDecimal().ShouldBe(35m);
        first.GetProperty("dimensions").GetProperty("unit").GetString().ShouldBe("cm");
        first.GetProperty("shipping").GetString().ShouldNotBeNull().ShouldContain("US:-:Standard Ground:7.50 USD");
        first.GetProperty("shipping_price").GetString().ShouldBe("7.50 USD");

        // Seller & return policies
        first.GetProperty("seller_url").GetString().ShouldBe("https://acme.example.com/");
        first.GetProperty("seller_privacy_policy").GetString().ShouldBe("https://acme.example.com/privacy");
        first.GetProperty("seller_tos").GetString().ShouldBe("https://acme.example.com/terms");
        first.GetProperty("accepts_returns").GetBoolean().ShouldBeTrue();
        first.GetProperty("return_deadline_in_days").GetInt32().ShouldBe(30);
        first.GetProperty("return_policy").GetString().ShouldBe("https://acme.example.com/returns");

        // Custom labels mapped to OpenAI ads_metadata object
        var adsMetadata = first.GetProperty("ads_metadata");
        adsMetadata.GetProperty("campaign_tier").GetString().ShouldBe("hero_sku");
        adsMetadata.GetProperty("custom_label_1").GetString().ShouldBe("q4_push");

        // Custom standard + arbitrary attributes
        first.GetProperty("material").GetString().ShouldBe("Organic Cotton");
        first.GetProperty("sustainability_badge").GetString().ShouldBe("B-Corp");
    }

    [Fact]
    public async Task GenerateAsync_JsonArrayFormat_EmitsValidJsonArrayMatchingJsonlContent()
    {
        await SeedMultiVariantScenarioAsync();
        var generator = CreateGenerator();

        var feed = CreateOpenAiFeed(Constants.ProductFeedFormats.Json);
        var result = await generator.GenerateAsync(feed);

        result.Format.ShouldBe(Constants.ProductFeedFormats.Json);
        result.ContentType.ShouldBe("application/json; charset=utf-8");
        result.FileExtension.ShouldBe("json");
        result.ItemCount.ShouldBe(2);

        using var doc = JsonDocument.Parse(result.Content);
        doc.RootElement.ValueKind.ShouldBe(JsonValueKind.Array);
        doc.RootElement.GetArrayLength().ShouldBe(2);

        var first = doc.RootElement[0];
        first.GetProperty("item_id").GetString().ShouldNotBeNullOrWhiteSpace();
        first.GetProperty("target_countries").ValueKind.ShouldBe(JsonValueKind.Array);
        first.GetProperty("is_eligible_search").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task GenerateAsync_CsvFormat_EscapesQuotesCommasAndSerializesStructuredCells()
    {
        var (_, variantA, _) = await SeedMultiVariantScenarioAsync(
            descriptionHtml: "<p>Soft, \"warm\" merino wool hoodie.</p>");
        var generator = CreateGenerator();

        var feed = CreateOpenAiFeed(Constants.ProductFeedFormats.Csv);
        feed.CustomLabelsJson = JsonSerializer.Serialize(new List<ProductFeedCustomLabelConfig>
        {
            new() { Slot = 0, Key = "best_seller", SourceType = "static", StaticValue = "top_10" }
        }, JsonOptions);

        var result = await generator.GenerateAsync(feed);

        result.Format.ShouldBe(Constants.ProductFeedFormats.Csv);
        result.ContentType.ShouldBe("text/csv; charset=utf-8");
        result.FileExtension.ShouldBe("csv");
        result.ItemCount.ShouldBe(2);

        var rows = ParseCsvRows(result.Content);
        rows.Count.ShouldBe(3); // header + 2 items

        var header = rows[0];
        header.ShouldContain("item_id");
        header.ShouldContain("title");
        header.ShouldContain("description");
        header.ShouldContain("target_countries");
        header.ShouldContain("variant_dict");
        header.ShouldContain("ads_metadata");

        var firstRow = rows
            .Skip(1)
            .Select(r => ToRowDictionary(header, r))
            .Single(r => r["item_id"] == variantA.Id.ToString());
        firstRow["description"].ShouldBe("Soft, \"warm\" merino wool hoodie.");
        firstRow["target_countries"].ShouldBe("[\"US\",\"CA\"]");
        firstRow["is_eligible_search"].ShouldBe("true");
        firstRow["listing_has_variations"].ShouldBe("true");

        // Structured JSON fields remain valid JSON inside CSV cells
        using var adsDoc = JsonDocument.Parse(firstRow["ads_metadata"]);
        adsDoc.RootElement.GetProperty("best_seller").GetString().ShouldBe("top_10");

        using var varDoc = JsonDocument.Parse(firstRow["variant_dict"]);
        varDoc.RootElement.GetProperty("color").GetString().ShouldBe("Navy");
    }

    [Fact]
    public async Task GenerateAsync_TsvFormat_ProducesCleanTabDelimitedRowsWithoutUnescapedTabs()
    {
        await SeedMultiVariantScenarioAsync(
            descriptionHtml: "<p>Line one\twith tab\nand newline.</p>");
        var generator = CreateGenerator();

        var feed = CreateOpenAiFeed(Constants.ProductFeedFormats.Tsv);
        var result = await generator.GenerateAsync(feed);

        result.Format.ShouldBe(Constants.ProductFeedFormats.Tsv);
        result.ContentType.ShouldBe("text/tab-separated-values; charset=utf-8");
        result.FileExtension.ShouldBe("tsv");
        result.ItemCount.ShouldBe(2);

        var lines = result.Content.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(3); // header + 2 rows (no raw embedded newline breaking row count)
        var headerCols = lines[0].Split('\t');
        var row1Cols = lines[1].Split('\t');
        row1Cols.Length.ShouldBe(headerCols.Length);

        var descIndex = Array.IndexOf(headerCols, "description");
        row1Cols[descIndex].ShouldNotContain("\t");
        row1Cols[descIndex].ShouldNotContain("\n");
    }

    [Fact]
    public async Task GenerateAsync_MultiBatchMatchesSingleBatch_AcrossJsonlAndCsv()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Main", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        for (var i = 1; i <= 5; i++)
        {
            var root = dataBuilder.CreateProductRoot($"OpenAI Batch Item {i}", taxGroup);
            root.RootUrl = $"openai-batch-{i}";
            root.Description = $"Description for item {i}";
            var variant = dataBuilder.CreateProduct($"Variant {i}", root, price: 20m + i);
            variant.Sku = $"OAI-{i}";
            variant.Images = [$"https://cdn.example.com/item-{i}.jpg"];
            dataBuilder.AddWarehouseToProductRoot(root, warehouse);
            dataBuilder.CreateProductWarehouse(variant, warehouse, stock: 10);
        }

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var generator = CreateGenerator();

        foreach (var format in new[] { Constants.ProductFeedFormats.Jsonl, Constants.ProductFeedFormats.Json, Constants.ProductFeedFormats.Csv })
        {
            var feed = CreateOpenAiFeed(format);

            generator.BatchSize = 500;
            var singleBatch = await generator.GenerateAsync(feed);

            generator.BatchSize = 2;
            var multiBatch = await generator.GenerateAsync(feed);

            multiBatch.ItemCount.ShouldBe(5);
            multiBatch.Content.ShouldBe(singleBatch.Content);
        }
    }

    private OpenAiProductFeedGenerator CreateGenerator(
        Mock<IShippingProviderManager>? shippingProviderManagerMock = null,
        IShippingCostResolver? shippingCostResolver = null)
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

        shippingProviderManagerMock ??= new Mock<IShippingProviderManager>();
        if (shippingProviderManagerMock.Setups.Count == 0)
        {
            shippingProviderManagerMock
                .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
        }

        return new OpenAiProductFeedGenerator(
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
            NullLogger<OpenAiProductFeedGenerator>.Instance,
            shippingCostResolver: shippingCostResolver);
    }

    private async Task<(ProductRoot Root, Product VariantA, Product VariantB)> SeedMultiVariantScenarioAsync(
        string descriptionHtml = "<p>Soft <strong>merino wool</strong> hoodie with ribbed cuffs.</p>")
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var warehouse = dataBuilder.CreateWarehouse("US Warehouse", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        var shippingOption = dataBuilder.CreateShippingOption("Standard Ground", warehouse, fixedCost: 7.50m);
        shippingOption.ProviderKey = "flat-rate";

        var productRoot = dataBuilder.CreateProductRoot("Merino Hoodie", taxGroup);
        productRoot.RootUrl = "merino-hoodie";
        productRoot.Description = descriptionHtml;
        productRoot.GoogleShoppingFeedCategory = "Apparel & Accessories > Clothing > Shirts & Tops";
        productRoot.DefaultPackageConfigurations =
        [
            new ProductPackage { Weight = 0.65m, LengthCm = 35m, WidthCm = 25m, HeightCm = 8m }
        ];

        var colorOption = new ProductOption
        {
            Id = Guid.NewGuid(),
            Name = "Color",
            IsVariant = true,
            ProductOptionValues =
            [
                new ProductOptionValue { Id = Guid.NewGuid(), Name = "Navy" },
                new ProductOptionValue { Id = Guid.NewGuid(), Name = "Forest" }
            ]
        };
        var sizeOption = new ProductOption
        {
            Id = Guid.NewGuid(),
            Name = "Size",
            IsVariant = true,
            ProductOptionValues =
            [
                new ProductOptionValue { Id = Guid.NewGuid(), Name = "M" }
            ]
        };
        productRoot.ProductOptions = [colorOption, sizeOption];

        var variantA = dataBuilder.CreateProduct("Navy / M", productRoot, price: 95m, isDefault: true);
        variantA.OnSale = true;
        variantA.PreviousPrice = 120m;
        variantA.Sku = "HOODIE-NVY-M";
        variantA.ShoppingFeedBrand = "Nordic Loom";
        variantA.Url = "https://test.example.com/products/merino-hoodie-navy-m";
        variantA.Images = ["https://cdn.example.com/hoodie-navy.jpg", "https://cdn.example.com/hoodie-navy-back.jpg"];
        variantA.VariantOptionsKey = $"{colorOption.ProductOptionValues[0].Id},{sizeOption.ProductOptionValues[0].Id}";

        var variantB = dataBuilder.CreateProduct("Forest / M", productRoot, price: 120m, isDefault: false);
        variantB.Sku = "HOODIE-FOR-M";
        variantB.ShoppingFeedBrand = "Nordic Loom";
        variantB.Url = "https://test.example.com/products/merino-hoodie-forest-m";
        variantB.Images = ["https://cdn.example.com/hoodie-forest.jpg"];
        variantB.VariantOptionsKey = $"{colorOption.ProductOptionValues[1].Id},{sizeOption.ProductOptionValues[0].Id}";

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(variantA, warehouse, stock: 15);
        dataBuilder.CreateProductWarehouse(variantB, warehouse, stock: 8);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        return (productRoot, variantA, variantB);
    }

    private static ProductFeed CreateOpenAiFeed(string format) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = $"OpenAI {format.ToUpperInvariant()} Feed",
            Slug = $"openai-{format}-{Guid.NewGuid():N}",
            IsEnabled = true,
            Channel = Constants.ProductFeedChannels.OpenAi,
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
                UtmSource = "chatgpt",
                OpenAi = new ProductFeedOpenAiOptions
                {
                    IsEligibleSearch = true,
                    IsEligibleCheckout = true,
                    IsAdsEligible = true,
                    TargetCountries = ["US", "CA"],
                    StoreCountry = "US",
                    SellerName = "Acme Outfitters",
                    SellerUrl = "https://acme.example.com",
                    SellerPrivacyPolicyUrl = "https://acme.example.com/privacy",
                    SellerTosUrl = "https://acme.example.com/terms",
                    AcceptsReturns = true,
                    ReturnDeadlineInDays = 30,
                    ReturnPolicyUrl = "https://acme.example.com/returns",
                    ShippingFormat = "both",
                    IncludeVariantDict = true,
                    IncludeAdsMetadata = true,
                    AllowCustomAttributes = true
                }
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
        var cell = new System.Text.StringBuilder();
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
