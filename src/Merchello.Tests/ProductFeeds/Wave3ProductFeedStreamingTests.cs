using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

/// <summary>
/// Wave 3 regression tests for MEM-04: keyset-paged XmlWriter streaming in GoogleProductFeedGenerator
/// and atomic file-backed artifact serving in ProductFeedService.
/// </summary>
[Collection("Integration Tests")]
public class Wave3ProductFeedStreamingTests : IClassFixture<ServiceTestFixture>
{
    private static readonly XNamespace GoogleNs = "http://base.google.com/ns/1.0";

    private readonly ServiceTestFixture _fixture;

    public Wave3ProductFeedStreamingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task GenerateAsync_MultiBatchMatchesSingleBatchAndHonorsFiltersAndVariantGroupId()
    {
        // Arrange - Seed 6 products across 2 product types, 2 collections, including:
        // - a multi-variant root where 1 sibling has RemoveFromFeed = true (remaining sibling must still emit item_group_id!)
        // - a root in an excluded product type
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Feed Warehouse", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 10m);
        var includedType = dataBuilder.CreateProductType("Included Apparel");
        var excludedType = dataBuilder.CreateProductType("Excluded Books");
        var includedCollection = dataBuilder.CreateProductCollection("Featured");

        // Multi-variant root: 2 variants, 1 hidden via RemoveFromFeed = true
        var multiRoot = dataBuilder.CreateProductRoot("Multi Variant Shirt", taxGroup, includedType);
        multiRoot.RootUrl = "multi-shirt";
        multiRoot.Collections.Add(includedCollection);
        var visibleSibling = dataBuilder.CreateProduct("Shirt Red", multiRoot, price: 29.99m);
        visibleSibling.Sku = "SHIRT-RED";
        visibleSibling.RemoveFromFeed = false;
        var hiddenSibling = dataBuilder.CreateProduct("Shirt Blue", multiRoot, price: 29.99m);
        hiddenSibling.Sku = "SHIRT-BLUE";
        hiddenSibling.RemoveFromFeed = true;
        dataBuilder.AddWarehouseToProductRoot(multiRoot, warehouse);
        dataBuilder.CreateProductWarehouse(visibleSibling, warehouse, stock: 10);
        dataBuilder.CreateProductWarehouse(hiddenSibling, warehouse, stock: 10);

        // 4 more single-variant roots in includedType + includedCollection (5 visible items total -> 3 batches at BatchSize = 2)
        for (var i = 1; i <= 4; i++)
        {
            var root = dataBuilder.CreateProductRoot($"Included Item {i}", taxGroup, includedType);
            root.RootUrl = $"included-item-{i}";
            root.Collections.Add(includedCollection);
            var variant = dataBuilder.CreateProduct($"Included Variant {i}", root, price: 10m + i);
            variant.Sku = $"INC-{i}";
            dataBuilder.AddWarehouseToProductRoot(root, warehouse);
            dataBuilder.CreateProductWarehouse(variant, warehouse, stock: 5);
        }

        // Excluded type product (must be pushed down and excluded by SQL Where)
        var excludedRoot = dataBuilder.CreateProductRoot("Excluded Book", taxGroup, excludedType);
        excludedRoot.RootUrl = "excluded-book";
        excludedRoot.Collections.Add(includedCollection);
        var excludedVariant = dataBuilder.CreateProduct("Hardcover", excludedRoot, price: 15m);
        excludedVariant.Sku = "BOOK-1";
        dataBuilder.AddWarehouseToProductRoot(excludedRoot, warehouse);
        dataBuilder.CreateProductWarehouse(excludedVariant, warehouse, stock: 5);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var filterConfig = new ProductFeedFilterConfig
        {
            ProductTypeIds = [includedType.Id],
            CollectionIds = [includedCollection.Id]
        };

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "US Shopping Feed",
            Slug = "us-shopping-feed",
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IsEnabled = true,
            FilterConfigJson = JsonSerializer.Serialize(filterConfig, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            })
        };

        var generator = CreateGenerator();

        // Act - Generate with BatchSize = 500 (single batch) vs BatchSize = 2 (3 keyset batches)
        generator.BatchSize = 500;
        var singleBatchResult = await generator.GenerateAsync(feed);

        generator.BatchSize = 2;
        var multiBatchResult = await generator.GenerateAsync(feed);

        // Assert - Exact byte-for-byte XML equivalence across batch sizes!
        multiBatchResult.ItemCount.ShouldBe(5);
        multiBatchResult.Xml.ShouldBe(singleBatchResult.Xml);

        var doc = XDocument.Parse(multiBatchResult.Xml);
        var items = doc.Descendants("item").ToList();
        items.Count.ShouldBe(5);

        var emittedIds = items.Select(i => i.Element(GoogleNs + "id")!.Value).ToHashSet();
        emittedIds.ShouldContain(visibleSibling.Id.ToString());
        emittedIds.ShouldNotContain(hiddenSibling.Id.ToString());
        emittedIds.ShouldNotContain(excludedVariant.Id.ToString());

        // Visible sibling of a 2-variant root MUST retain item_group_id even though its sibling has RemoveFromFeed = true
        var siblingItem = items.Single(i => i.Element(GoogleNs + "id")!.Value == visibleSibling.Id.ToString());
        siblingItem.Element(GoogleNs + "item_group_id").ShouldNotBeNull().Value.ShouldBe(multiRoot.Id.ToString());
    }

    [Fact]
    public async Task ProductFeedService_GetProductsXmlFilePathAsync_StreamsAtomicFileArtifact()
    {
        // Arrange
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Artifact Warehouse", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 10m);
        var root = dataBuilder.CreateProductRoot("Artifact Jacket", taxGroup);
        root.RootUrl = "artifact-jacket";
        var variant = dataBuilder.CreateProduct("Jacket M", root, price: 89.99m);
        variant.Sku = "JACKET-M";
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(variant, warehouse, stock: 12);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var generator = CreateGenerator();
        var promotionGeneratorMock = new Mock<IGooglePromotionFeedGenerator>();
        promotionGeneratorMock
            .Setup(x => x.GenerateAsync(It.IsAny<ProductFeed>(), It.IsAny<ProductFeedGenerationResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductPromotionFeedGenerationResult
            {
                Xml = "<rss version=\"2.0\"><channel></channel></rss>",
                PromotionCount = 0,
                Warnings = []
            });
        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(x => x.GetResolvers()).Returns([]);
        resolverRegistryMock.Setup(x => x.GetResolver(It.IsAny<string>())).Returns((IProductFeedValueResolver?)null);

        var feedService = new ProductFeedService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFeedFactory(),
            new SlugHelper(),
            generator,
            promotionGeneratorMock.Object,
            resolverRegistryMock.Object,
            _fixture.CacheServiceMock.Object,
            NullLogger<ProductFeedService>.Instance);
        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-feed-tests-{Guid.NewGuid():N}");
        feedService.FeedArtifactDirectory = tempDir;

        try
        {
            var createResult = await feedService.CreateFeedAsync(new CreateProductFeedDto
            {
                Name = "File Artifact Feed",
                CountryCode = "US",
                CurrencyCode = "USD",
                LanguageCode = "en",
                IsEnabled = true
            });
            createResult.Success.ShouldBeTrue();
            var slug = createResult.ResultObject!.Slug;

            // Act
            var filePath = await feedService.GetProductsXmlFilePathAsync(slug);
            var xmlText = await feedService.GetProductsXmlAsync(slug);

            // Assert
            filePath.ShouldNotBeNullOrWhiteSpace();
            File.Exists(filePath!).ShouldBeTrue();
            xmlText.ShouldNotBeNullOrWhiteSpace();
            var doc = XDocument.Parse(xmlText!);
            doc.Descendants("item").Count().ShouldBe(1);
            doc.Descendants("item").Single().Element(GoogleNs + "id").ShouldNotBeNull().Value.ShouldBe(variant.Id.ToString());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private GoogleProductFeedGenerator CreateGenerator()
    {
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(x => x.GetResolvers()).Returns([]);
        resolverRegistryMock.Setup(x => x.GetResolver(It.IsAny<string>())).Returns((IProductFeedValueResolver?)null);

        var mediaUrlResolverMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? value) => value);

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        return new GoogleProductFeedGenerator(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IExchangeRateCache>(),
            taxServiceMock.Object,
            resolverRegistryMock.Object,
            mediaUrlResolverMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<GoogleProductFeedGenerator>.Instance);
    }
}
