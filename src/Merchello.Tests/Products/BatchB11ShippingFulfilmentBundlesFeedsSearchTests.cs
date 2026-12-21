using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Regression tests for Audit Batch B11 covering:
/// - S08-01: ShippingService.GetShippingSummaryForReview uses $"flat-{shippingOption.Id}" for WarehouseProviderConfig exclusions/markups
/// - S08-02: FulfilmentCancellationHandler cancels 3PL orders transitioning OnHold -> Cancelled when FulfilmentProviderReference is populated
/// - S09-03: InventoryService.ResolveExplodedBundleComponentsInDbAsync memoized DAG resolution &amp; explicit cycle rejection
/// - S09-04: ProductFeedService.PreviewAsync &amp; ValidateAsync stream via GenerateToStreamAsync without buffering full feed strings in RAM
/// - S09-06: ProductFeedService.CleanupFeedArtifacts removes stale pre-compressed *.gz artifacts alongside superseded source files
/// - S09-08: SearchBundleAvailabilityHelper treats digital-only ExplodeComponents bundles as unconditionally in stock
/// </summary>
[Collection("Integration Tests")]
public class BatchB11ShippingFulfilmentBundlesFeedsSearchTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BatchB11ShippingFulfilmentBundlesFeedsSearchTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S08_01_GetShippingSummaryForReview_FallbackEnforcesFlatPrefixedExclusionsAndServiceMarkups()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Hub", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Widget", taxGroup, productType);
        var product = builder.CreateProduct("WID-1", root, 50m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);

        var excludedOption = builder.CreateShippingOption("Excluded Flat", warehouse, fixedCost: 10m);
        excludedOption.IsEnabled = true;
        var markedUpOption = builder.CreateShippingOption("MarkedUp Flat", warehouse, fixedCost: 20m);
        markedUpOption.IsEnabled = true;
        await builder.SaveChangesAsync();

        // Configure WarehouseProviderConfig for "flat-rate" using canonical "flat-{id}" service codes
        var whConfig = new WarehouseProviderConfig
        {
            Id = Guid.NewGuid(),
            WarehouseId = warehouse.Id,
            ProviderKey = "flat-rate",
            IsEnabled = true,
            ExcludedServiceTypesJson = JsonSerializer.Serialize(new[] { $"flat-{excludedOption.Id}" }),
            ServiceMarkupsJson = JsonSerializer.Serialize(new Dictionary<string, decimal>
            {
                [$"flat-{markedUpOption.Id}"] = 25m
            })
        };

        var whConfigServiceMock = new Mock<IWarehouseProviderConfigService>();
        whConfigServiceMock
            .Setup(s => s.GetByProviderAsync("flat-rate", It.IsAny<CancellationToken>()))
            .ReturnsAsync([whConfig]);

        var lineItem = new LineItem
        {
            Id = Guid.NewGuid(),
            ProductId = product.Id,
            Sku = product.Sku,
            Name = product.Name,
            Quantity = 1,
            Amount = 50m,
            LineItemType = LineItemType.Product
        };
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            LineItems = [lineItem]
        };
        var shippingAddress = new Address { CountryCode = "US", PostalCode = "10001" };

        // Force fallback flat-rate evaluation by having the grouping strategy return a group with empty AvailableShippingOptions
        var strategyMock = new Mock<IOrderGroupingStrategy>();
        strategyMock
            .Setup(s => s.GroupItemsAsync(It.IsAny<OrderGroupingContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderGroupingResult
            {
                Groups =
                [
                    new OrderGroup
                    {
                        GroupId = warehouse.Id,
                        GroupName = warehouse.Name!,
                        WarehouseId = warehouse.Id,
                        AvailableShippingOptions = [],
                        LineItems =
                        [
                            new ShippingLineItem
                            {
                                LineItemId = lineItem.Id,
                                Sku = product.Sku!,
                                Name = product.Name!,
                                Quantity = 1,
                                Amount = 50m
                            }
                        ]
                    }
                ]
            });

        var resolverMock = new Mock<IOrderGroupingStrategyResolver>();
        resolverMock.Setup(r => r.GetStrategy()).Returns(strategyMock.Object);

        var shippingService = new ShippingService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            resolverMock.Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IShippingOptionEligibilityService>(),
            _fixture.GetService<IShippingProviderManager>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            NullLogger<ShippingService>.Instance,
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            shippingCostResolver: _fixture.GetService<IShippingCostResolver>(),
            warehouseProviderConfigService: whConfigServiceMock.Object);

        // 1. Excluded option MUST be omitted on fallback evaluation
        var excludedSummary = await shippingService.GetShippingSummaryForReview(
            basket,
            shippingAddress,
            new Dictionary<Guid, string>
            {
                [warehouse.Id] = $"so:{excludedOption.Id}"
            });
        excludedSummary.Shipments.ShouldBeEmpty();

        // 2. Marked-up option MUST apply the 25% flat-rate markup ($20 * 1.25 = $25)
        var markedUpSummary = await shippingService.GetShippingSummaryForReview(
            basket,
            shippingAddress,
            new Dictionary<Guid, string>
            {
                [warehouse.Id] = $"so:{markedUpOption.Id}"
            });
        markedUpSummary.Shipments.Count.ShouldBe(1);
        markedUpSummary.Shipments[0].ShippingCost.ShouldBe(25m);
    }

    [Fact]
    public async Task S08_02_FulfilmentCancellationHandler_CancelsOnHoldOrdersWithProviderReferenceAndSkipsUnsubmittedHolds()
    {
        var fulfilmentMock = new Mock<IFulfilmentService>();
        fulfilmentMock
            .Setup(f => f.CancelOrderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Order> { ResultObject = new Order() });

        var handler = new FulfilmentCancellationHandler(
            fulfilmentMock.Object,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentCancellationHandler>.Instance);

        // 1. 3PL-submitted order placed OnHold (e.g., ShipBob exception/hold) then Cancelled -> MUST cancel at 3PL
        var submittedOnHoldOrder = new Order
        {
            Id = Guid.NewGuid(),
            Status = OrderStatus.Cancelled,
            FulfilmentProviderReference = "SB-HOLD-999"
        };
        await handler.HandleAsync(
            new OrderStatusChangedNotification(submittedOnHoldOrder, OrderStatus.OnHold, OrderStatus.Cancelled),
            CancellationToken.None);

        fulfilmentMock.Verify(f => f.CancelOrderAsync(submittedOnHoldOrder.Id, It.IsAny<CancellationToken>()), Times.Once);

        // 2. Unsubmitted OnHold order (e.g., post-purchase upsell hold, no FulfilmentProviderReference) -> MUST skip
        var unsubmittedOnHoldOrder = new Order
        {
            Id = Guid.NewGuid(),
            Status = OrderStatus.Cancelled,
            FulfilmentProviderReference = null
        };
        await handler.HandleAsync(
            new OrderStatusChangedNotification(unsubmittedOnHoldOrder, OrderStatus.OnHold, OrderStatus.Cancelled),
            CancellationToken.None);

        fulfilmentMock.Verify(f => f.CancelOrderAsync(unsubmittedOnHoldOrder.Id, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S09_03_InventoryService_BundleExplosion_MemoizesDiamondDagBeyond256PathsAndRejectsCycles()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Bundle", "bundle");

        // Create 1 physical leaf + 9-level diamond DAG (2^9 = 512 paths, 19 unique nodes!)
        var leafRoot = builder.CreateProductRoot("Leaf SKU", taxGroup, productType);
        var leaf = builder.CreateProduct("LEAF-1", leafRoot, 1m);

        var levels = new List<(Product Left, Product Right)>();
        for (var lvl = 0; lvl < 9; lvl++)
        {
            var r1 = builder.CreateProductRoot($"DagL{lvl}A", taxGroup, productType);
            var p1 = builder.CreateProduct($"DAG-{lvl}-A", r1, 1m);
            p1.IsBundle = true;
            p1.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;

            var r2 = builder.CreateProductRoot($"DagL{lvl}B", taxGroup, productType);
            var p2 = builder.CreateProduct($"DAG-{lvl}-B", r2, 1m);
            p2.IsBundle = true;
            p2.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
            levels.Add((p1, p2));
        }

        var topRoot = builder.CreateProductRoot("Top Diamond Bundle", taxGroup, productType);
        var topBundle = builder.CreateProduct("TOP-DAG", topRoot, 100m);
        topBundle.IsBundle = true;
        topBundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;

        // Also seed a cyclic bundle pair (CycleA -> CycleB -> CycleA)
        var cycleARoot = builder.CreateProductRoot("Cycle A", taxGroup, productType);
        var cycleA = builder.CreateProduct("CYC-A", cycleARoot, 10m);
        cycleA.IsBundle = true;
        cycleA.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;

        var cycleBRoot = builder.CreateProductRoot("Cycle B", taxGroup, productType);
        var cycleB = builder.CreateProduct("CYC-B", cycleBRoot, 10m);
        cycleB.IsBundle = true;
        cycleB.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;

        await builder.SaveChangesAsync();

        var edges = new List<ProductBundleComponent>
        {
            new() { Id = Guid.NewGuid(), BundleProductId = topBundle.Id, ComponentProductId = levels[0].Left.Id, Quantity = 1, SortOrder = 0 },
            new() { Id = Guid.NewGuid(), BundleProductId = topBundle.Id, ComponentProductId = levels[0].Right.Id, Quantity = 1, SortOrder = 1 }
        };

        for (var lvl = 0; lvl < levels.Count - 1; lvl++)
        {
            var (currL, currR) = levels[lvl];
            var (nextL, nextR) = levels[lvl + 1];
            edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = currL.Id, ComponentProductId = nextL.Id, Quantity = 1, SortOrder = 0 });
            edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = currL.Id, ComponentProductId = nextR.Id, Quantity = 1, SortOrder = 1 });
            edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = currR.Id, ComponentProductId = nextL.Id, Quantity = 1, SortOrder = 0 });
            edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = currR.Id, ComponentProductId = nextR.Id, Quantity = 1, SortOrder = 1 });
        }

        // Bottom level connects to leaf (2 edges from each bottom node -> 2^10 = 1024? Or 1 edge each -> 2^9 = 512!)
        var (botL, botR) = levels[^1];
        edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = botL.Id, ComponentProductId = leaf.Id, Quantity = 1, SortOrder = 0 });
        edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = botR.Id, ComponentProductId = leaf.Id, Quantity = 1, SortOrder = 0 });

        // Cycle edges
        edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = cycleA.Id, ComponentProductId = cycleB.Id, Quantity = 1, SortOrder = 0 });
        edges.Add(new ProductBundleComponent { Id = Guid.NewGuid(), BundleProductId = cycleB.Id, ComponentProductId = cycleA.Id, Quantity = 1, SortOrder = 0 });

        _fixture.DbContext.ProductBundleComponents.AddRange(edges);
        await _fixture.DbContext.SaveChangesAsync();

        await using var db = _fixture.CreateDbContext();

        // 1. Diamond DAG (512 paths > old 256 limit) resolves exact 512 leaf count with zero silent truncation
        var resolved = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, topBundle.Id, CancellationToken.None);
        resolved.Count.ShouldBe(1);
        resolved[0].ComponentProductId.ShouldBe(leaf.Id);
        resolved[0].Quantity.ShouldBe(512);

        // 2. Cyclic bundle throws InvalidOperationException explicitly instead of returning bundle A as a physical leaf
        await Should.ThrowAsync<InvalidOperationException>(() =>
            InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, cycleA.Id, CancellationToken.None));
    }

    [Fact]
    public async Task S09_04_And_S09_06_ProductFeedService_StreamsPreviewAndValidationAndCleansStaleGzArtifacts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-b11-feeds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var p1Id = Guid.NewGuid();
            var p2Id = Guid.NewGuid();

            // Adjacent minified <item>...</item><item>...</item> XML to verify streaming XmlReader handles both items cleanly!
            var minifiedXml =
                """<?xml version="1.0" encoding="utf-8"?><rss version="2.0" xmlns:g="http://base.google.com/ns/1.0"><channel>""" +
                $"""<item><g:id>{p1Id}</g:id><g:title>Good Item</g:title><g:description>Clean text</g:description><g:link>https://shop.example/p1</g:link><g:image_link>https://shop.example/p1.jpg</g:image_link><g:availability>in_stock</g:availability><g:price>10.00 USD</g:price><g:identifier_exists>no</g:identifier_exists></item>""" +
                $"""<item><g:id>{p2Id}</g:id><g:title>Bad Item</g:title><g:description>Clean text</g:description><g:link>https://shop.example/p2</g:link><g:image_link>https://shop.example/p2.jpg</g:image_link><g:availability>bogus_status</g:availability><g:price>15.00 USD</g:price><g:identifier_exists>no</g:identifier_exists></item>""" +
                """</channel></rss>""";

            var observedStreams = new List<Stream>();
            var googleGenMock = new Mock<IGoogleProductFeedGenerator>(MockBehavior.Strict);
            googleGenMock
                .Setup(g => g.GenerateToStreamAsync(It.IsAny<ProductFeed>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .Returns<ProductFeed, Stream, CancellationToken>(async (_, outputStream, ct) =>
                {
                    observedStreams.Add(outputStream);
                    var bytes = Encoding.UTF8.GetBytes(minifiedXml);
                    await outputStream.WriteAsync(bytes, ct);
                    return new ProductFeedGenerationResult
                    {
                        ItemCount = 2,
                        Items =
                        [
                            new ProductFeedGeneratedItem { ProductId = p1Id, ProductRootId = Guid.NewGuid(), ItemId = p1Id.ToString() },
                            new ProductFeedGeneratedItem { ProductId = p2Id, ProductRootId = Guid.NewGuid(), ItemId = p2Id.ToString() }
                        ]
                    };
                });

            var promoGenMock = new Mock<IGooglePromotionFeedGenerator>();
            promoGenMock
                .Setup(p => p.GenerateAsync(It.IsAny<ProductFeed>(), It.IsAny<ProductFeedGenerationResult>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProductPromotionFeedGenerationResult { PromotionCount = 0, Xml = "<rss/>" });

            var feed = new ProductFeed
            {
                Id = Guid.NewGuid(),
                Name = "B11 Streaming Feed",
                Slug = $"b11-feed-{Guid.NewGuid():N}",
                Channel = Constants.ProductFeedChannels.GoogleShopping,
                Format = Constants.ProductFeedFormats.Xml,
                CountryCode = "US",
                CurrencyCode = "USD",
                LanguageCode = "en",
                IsEnabled = true
            };
            _fixture.DbContext.ProductFeeds.Add(feed);
            await _fixture.DbContext.SaveChangesAsync();

            var feedService = new ProductFeedService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                new ProductFeedFactory(),
                new SlugHelper(),
                googleGenMock.Object,
                promoGenMock.Object,
                Mock.Of<IProductFeedResolverRegistry>(),
                _fixture.CacheServiceMock.Object,
                NullLogger<ProductFeedService>.Instance,
                storeContext: _fixture.GetService<IStoreContext>(),
                multiStoreService: _fixture.GetService<IMerchelloMultiStoreService>())
            {
                FeedArtifactDirectory = tempDir
            };

            // 1. S09-04 PreviewAsync MUST stream directly to Stream.Null (never calling GenerateAsync!)
            var preview = await feedService.PreviewAsync(feed.Id);
            preview.ShouldNotBeNull();
            preview.Error.ShouldBeNull();
            preview.ProductItemCount.ShouldBe(2);
            preview.SampleProductIds.ShouldBe([p1Id.ToString(), p2Id.ToString()]);
            observedStreams.Last().ShouldBeSameAs(Stream.Null);

            // 2. S09-04 ValidateAsync MUST stream via temp FileStream (not GenerateAsync!), catch error on 2nd adjacent <item>, and clean temp file
            var validation = await feedService.ValidateAsync(feed.Id, new ValidateProductFeedDto
            {
                PreviewProductIds = [p1Id, p2Id],
                MaxIssues = 50
            });
            validation.ShouldNotBeNull();
            validation.ProductItemCount.ShouldBe(2);
            validation.Issues.ShouldContain(i => i.Code == "invalid_availability" && i.ProductId == p2Id.ToString());
            validation.ProductPreviews.Count.ShouldBe(2);
            Directory.GetFiles(tempDir, "validate-*.tmp").ShouldBeEmpty();

            // 3. S09-06 RebuildAsync MUST delete stale *.xml AND *.xml.gz files older than retention
            var staleXml = Path.Combine(tempDir, $"{feed.Id:N}-products-20200101000000000-old.xml");
            var staleGz = $"{staleXml}.gz";
            await File.WriteAllTextAsync(staleXml, "<rss/>");
            await File.WriteAllTextAsync(staleGz, "fake-gzip");
            var oldTimestamp = DateTime.UtcNow.AddHours(-1);
            File.SetLastWriteTimeUtc(staleXml, oldTimestamp);
            File.SetLastWriteTimeUtc(staleGz, oldTimestamp);

            var rebuild = await feedService.RebuildAsync(feed.Id);
            rebuild.ShouldNotBeNull();
            rebuild.Success.ShouldBeTrue(rebuild.Error);
            File.Exists(staleXml).ShouldBeFalse();
            File.Exists(staleGz).ShouldBeFalse();

            // Confirm GenerateAsync (in-memory) was NEVER invoked!
            googleGenMock.Verify(g => g.GenerateAsync(It.IsAny<ProductFeed>(), It.IsAny<CancellationToken>()), Times.Never);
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
    public async Task S09_08_SearchProviders_TreatDigitalOnlyExplodedBundlesWithoutWarehousesAsInStock()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Digital", 0m);
        var productType = builder.CreateProductType("Digital Pack", "digital-pack");
        var physicalWarehouse = builder.CreateWarehouse("Physical Warehouse", "US");

        // Digital component root + variant
        var digitalRoot = builder.CreateProductRoot("Ebook Component", taxGroup, productType);
        digitalRoot.IsDigitalProduct = true;
        var digitalVariant = builder.CreateProduct("EBOOK-1", digitalRoot, 10m);

        // Non-digital ExplodeComponents bundle root with NO ProductRootWarehouses, composed solely of the digital variant
        var bundleRoot = builder.CreateProductRoot("Ultimate Ebook Bundle", taxGroup, productType);
        bundleRoot.IsDigitalProduct = false;
        var bundleVariant = builder.CreateProduct("EBOOK-BUNDLE", bundleRoot, 20m);
        bundleVariant.IsBundle = true;
        bundleVariant.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        await builder.SaveChangesAsync();

        _fixture.DbContext.ProductBundleComponents.Add(new ProductBundleComponent
        {
            Id = Guid.NewGuid(),
            BundleProductId = bundleVariant.Id,
            ComponentProductId = digitalVariant.Id,
            Quantity = 2,
            SortOrder = 0
        });
        await _fixture.DbContext.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // 1. DatabaseSearchProvider with InStockOnly = true MUST return the digital-only bundle
        var dbProvider = new DatabaseSearchProvider(scopeProvider);
        var dbRes = await dbProvider.SearchAsync(new SearchQuery
        {
            Query = "Ultimate Ebook Bundle",
            InStockOnly = true,
            Page = 1,
            PageSize = 10
        });
        dbRes.Hits.Select(h => h.ProductRootId).ShouldContain(bundleRoot.Id);

        // 2. LuceneSearchProvider with InStockOnly = true MUST also return the digital-only bundle
        var luceneProvider = new LuceneSearchProvider(scopeProvider);
        await luceneProvider.RebuildIndexAsync();
        var luceneRes = await luceneProvider.SearchAsync(new SearchQuery
        {
            Query = "Ultimate Ebook Bundle",
            InStockOnly = true,
            Page = 1,
            PageSize = 10
        });
        luceneRes.Hits.Select(h => h.ProductRootId).ShouldContain(bundleRoot.Id);

        // 3. Direct helper check with restricted store AllowedWarehouseIds still evaluates digital-only bundle as in stock!
        await using var verifyDb = _fixture.CreateDbContext();
        var explodedMap = await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(
            verifyDb,
            [bundleVariant.Id],
            CancellationToken.None);
        SearchBundleAvailabilityHelper.IsRootInStock(
            bundleRoot,
            allowedWarehouseIds: [physicalWarehouse.Id],
            explodedMap).ShouldBeTrue();
    }
}
