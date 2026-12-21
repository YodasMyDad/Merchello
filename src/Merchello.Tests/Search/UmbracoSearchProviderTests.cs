using Examine;
using Examine.Lucene;
using Examine.Lucene.Directories;
using Examine.Lucene.Providers;
using Lucene.Net.Store;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Reflection;
using Merchello.Search;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Core.Search;
using Umbraco.Cms.Core.Search.Configuration;
using Umbraco.Cms.Core.Search.Indexing;
using Umbraco.Cms.Core.Search.Querying;
using Umbraco.Cms.Core.Search.Querying.Faceting;
using Umbraco.Cms.Core.Search.Querying.Filtering;
using Umbraco.Cms.Core.Search.Querying.Sorting;
using Umbraco.Cms.Search.Provider.Examine.Configuration;
using Umbraco.Cms.Search.Provider.Examine.Services;
using Xunit;
using SearchCoreIndexOptions = Umbraco.Cms.Core.Search.Configuration.IndexOptions;
using UmbracoISearcher = Umbraco.Cms.Core.Search.ISearcher;
using UmbracoSearchResult = Umbraco.Cms.Core.Search.Querying.SearchResult;

namespace Merchello.Tests.Search;

[Collection("Integration Tests")]
public class UmbracoSearchProviderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public UmbracoSearchProviderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task IndexProductAsync_EmitsStoreCurrencyMultiLanguageVariationsAvailabilityAndDeletesHiddenProducts()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("EU Hub", "DE");
        var productType = data.CreateProductType("Outerwear", "outerwear");
        var collection = data.CreateProductCollection("Winter");

        var root = data.CreateProductRoot("Storm Shell Jacket", productType: productType);
        root.Description = "<p>Waterproof <strong>3-layer</strong> shell</p>";
        root.Vendor = "Alpinist";
        root.Collections.Add(collection);
        data.AddWarehouseToProductRoot(root, warehouse);

        var varS = data.CreateProduct("Storm Shell S", root, price: 180m, isDefault: true);
        varS.Sku = "STM-S";
        data.CreateProductWarehouse(varS, warehouse, stock: 8, trackStock: true);

        var varL = data.CreateProduct("Storm Shell L", root, price: 195m, isDefault: false);
        varL.Sku = "STM-L";
        data.CreateProductWarehouse(varL, warehouse, stock: 2, trackStock: true);

        var customer = data.CreateCustomer("climber@example.com", "Max", "Berg");
        var invoice = data.CreateInvoice("climber@example.com", 540m, customer);
        var order = data.CreateOrder(invoice, warehouse, status: OrderStatus.Completed);
        data.CreateLineItem(order, varS, quantity: 3);

        await data.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.ProductRootTranslations.Add(new ProductRootTranslation
                {
                    ProductRootId = root.Id,
                    Culture = "de-DE",
                    RootName = "Sturm-Regenjacke",
                    Description = "<p>Wasserdichte Jacke</p>"
                });
                var link = db.ProductRootCollections
                    .Single(prc => prc.ProductRootId == root.Id && prc.CollectionId == collection.Id);
                link.SortOrder = 4;
                db.ProductReviews.Add(new ProductReview
                {
                    Id = Guid.NewGuid(),
                    ProductRootId = root.Id,
                    Rating = 5,
                    AuthorName = "Hans",
                    AuthorEmail = "hans@example.com",
                    Title = "Top",
                    Body = "Dry in heavy rain",
                    Status = ReviewStatus.Approved
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        string? indexedAlias = null;
        Guid? indexedId = null;
        List<Variation>? capturedVariations = null;
        List<IndexField>? capturedFields = null;
        List<Guid> deletedIds = [];

        var indexerMock = new Mock<IIndexer>();
        indexerMock
            .Setup(i => i.AddOrUpdateAsync(
                It.IsAny<string>(),
                It.IsAny<Guid>(),
                It.IsAny<UmbracoObjectTypes>(),
                It.IsAny<IEnumerable<Variation>>(),
                It.IsAny<IEnumerable<IndexField>>(),
                It.IsAny<ContentProtection?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, Guid, UmbracoObjectTypes, IEnumerable<Variation>, IEnumerable<IndexField>, ContentProtection?, CancellationToken>(
                (alias, id, _, variations, fields, _, _) =>
                {
                    indexedAlias = alias;
                    indexedId = id;
                    capturedVariations = variations.ToList();
                    capturedFields = fields.ToList();
                })
            .Returns(Task.CompletedTask);
        indexerMock
            .Setup(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Guid>, CancellationToken>((_, ids, _) => deletedIds.AddRange(ids))
            .Returns(Task.CompletedTask);

        var resolverMock = new Mock<IIndexerResolver>();
        resolverMock.Setup(r => r.GetIndexer(MerchelloSearchConstants.DefaultIndexAlias)).Returns(indexerMock.Object);

        var provider = new UmbracoSearchProvider(
            scopeProvider,
            NullLogger<UmbracoSearchProvider>.Instance,
            indexerResolver: resolverMock.Object);

        await provider.IndexProductAsync(root.Id);

        indexedAlias.ShouldBe(MerchelloSearchConstants.DefaultIndexAlias);
        indexedId.ShouldBe(root.Id);
        capturedVariations.ShouldNotBeNull();
        // Single invariant variation prevents duplicate hits/totals/facets when searching culture=null in Examine
        capturedVariations.Count.ShouldBe(1);
        capturedVariations.Single().Culture.ShouldBeNull();
        capturedVariations.Single().Segment.ShouldBeNull();

        capturedFields.ShouldNotBeNull();
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.MinPrice).Value.Decimals!.Single().ShouldBe(180m);
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.MaxPrice).Value.Decimals!.Single().ShouldBe(195m);
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.SalesCount).Value.Integers!.Single().ShouldBe(3);
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.AverageRating).Value.Decimals!.Single().ShouldBe(5m);
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.ReviewCount).Value.Integers!.Single().ShouldBe(1);
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.FeaturedOrder).Value.Integers!.Single().ShouldBe(4);
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.LocalizedNames && f.Culture == null)
            .Value.TextsR1!.ShouldContain("Sturm-Regenjacke");
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.LocalizedDescriptions && f.Culture == null)
            .Value.Texts!.ShouldContain("Wasserdichte Jacke");
        capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.Description && f.Culture == null)
            .Value.Texts!.Single().ShouldBe("Waterproof  3-layer  shell");

        var stockKeywords = capturedFields.Single(f => f.FieldName == MerchelloSearchFieldNames.InStockWarehouses).Value.Keywords!;
        stockKeywords.ShouldContain(MerchelloSearchConstants.InStockAnySentinel);
        stockKeywords.ShouldContain(warehouse.Id.ToString("D"));

        // Marking the product NoIndex must delete it from the Umbraco Search index
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var entity = await db.RootProducts.FindAsync(root.Id);
                entity!.NoIndex = true;
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        await provider.IndexProductAsync(root.Id);
        deletedIds.ShouldContain(root.Id);
    }

    [Fact]
    public async Task SearchAsync_TranslatesFiltersSortsMultiStoreAndHydratesOrderedHitsAndFacets()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK WH", "GB");
        var typeFootwear = data.CreateProductType("Footwear", "footwear");
        var collTrail = data.CreateProductCollection("Trail");

        var root1 = data.CreateProductRoot("Ridge Runner", productType: typeFootwear);
        root1.Collections.Add(collTrail);
        data.AddWarehouseToProductRoot(root1, warehouse);
        var var1 = data.CreateProduct("Ridge Runner 10", root1, price: 110m);
        var1.Sku = "RDG-10";
        data.CreateProductWarehouse(var1, warehouse, stock: 5);

        var root2 = data.CreateProductRoot("Summit Boot", productType: typeFootwear);
        root2.Collections.Add(collTrail);
        data.AddWarehouseToProductRoot(root2, warehouse);
        var var2 = data.CreateProduct("Summit Boot 10", root2, price: 160m);
        var2.Sku = "SMT-10";
        data.CreateProductWarehouse(var2, warehouse, stock: 5);

        await data.SaveChangesAsync();

        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeRes = await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk-search-store",
            DisplayName = "UK Search Store"
        });
        storeRes.Success.ShouldBeTrue();
        var store = storeRes.ResultObject!;
        (await multiStore.SetStoreProductsAsync(store.Id, true, [root1.Id, root2.Id])).Success.ShouldBeTrue();
        (await multiStore.SetStoreWarehousesAsync(store.Id, true, [warehouse.Id])).Success.ShouldBeTrue();

        List<Filter>? capturedFilters = null;
        List<Sorter>? capturedSorters = null;
        List<Facet>? capturedFacets = null;

        var searcherMock = new Mock<UmbracoISearcher>();
        searcherMock
            .Setup(s => s.SearchAsync(
                MerchelloSearchConstants.DefaultIndexAlias,
                It.IsAny<string?>(),
                It.IsAny<IEnumerable<Filter>?>(),
                It.IsAny<IEnumerable<Facet>?>(),
                It.IsAny<IEnumerable<Sorter>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<AccessContext?>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string?, IEnumerable<Filter>?, IEnumerable<Facet>?, IEnumerable<Sorter>?, string?, string?, AccessContext?, int, int, int, CancellationToken>(
                (_, _, filters, facets, sorters, _, _, _, _, _, _, _) =>
                {
                    capturedFilters = filters?.ToList();
                    capturedFacets = facets?.ToList();
                    capturedSorters = sorters?.ToList();
                })
            .ReturnsAsync(new UmbracoSearchResult(
                Total: 2,
                Documents:
                [
                    new Document(root2.Id, UmbracoObjectTypes.Unknown),
                    new Document(root1.Id, UmbracoObjectTypes.Unknown)
                ],
                Facets:
                [
                    new FacetResult(MerchelloSearchFieldNames.ProductTypeId, [new KeywordFacetValue(typeFootwear.Id.ToString("D"), 2)]),
                    new FacetResult(MerchelloSearchFieldNames.CollectionIds, [new KeywordFacetValue(collTrail.Id.ToString("D"), 2)])
                ]));

        var searcherResolverMock = new Mock<ISearcherResolver>();
        searcherResolverMock.Setup(r => r.GetSearcher(MerchelloSearchConstants.DefaultIndexAlias)).Returns(searcherMock.Object);

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var provider = new UmbracoSearchProvider(
            scopeProvider,
            NullLogger<UmbracoSearchProvider>.Instance,
            searcherResolver: searcherResolverMock.Object,
            multiStoreService: multiStore);

        var result = await provider.SearchAsync(new SearchQuery
        {
            Query = "boot",
            StoreId = store.Id,
            MinPrice = 100m,
            MaxPrice = 200m,
            InStockOnly = true,
            SortBy = SearchSortOptions.PriceDesc,
            IncludeFacets = true
        });

        result.ProviderKey.ShouldBe(MerchelloSearchConstants.ProviderKey);
        result.TotalCount.ShouldBe(2);
        // Preserves exact provider hit ordering (root2 first, then root1)
        result.Hits.Select(h => h.ProductRootId).ShouldBe([root2.Id, root1.Id]);

        capturedFilters.ShouldNotBeNull();
        // Multi-store catalog restriction uses scalable StoreIds keyword filter (no ProductRootId allowlist cap)
        capturedFilters.OfType<KeywordFilter>().ShouldContain(f =>
            f.FieldName == MerchelloSearchFieldNames.StoreIds &&
            f.Values.Contains(store.Id.ToString("D")));
        capturedFilters.OfType<KeywordFilter>().ShouldContain(f =>
            f.FieldName == MerchelloSearchFieldNames.InStockWarehouses &&
            f.Values.Contains(warehouse.Id.ToString("D")) &&
            f.Values.Contains(MerchelloSearchConstants.DigitalSentinel));
        capturedFilters.OfType<DecimalRangeFilter>().ShouldContain(f => f.FieldName == MerchelloSearchFieldNames.MaxPrice);
        capturedFilters.OfType<DecimalRangeFilter>().ShouldContain(f => f.FieldName == MerchelloSearchFieldNames.MinPrice);

        capturedSorters.ShouldNotBeNull();
        // PriceDesc sorts by MinPrice to match DatabaseSearchProvider & LuceneSearchProvider parity
        capturedSorters.First().ShouldBeOfType<DecimalSorter>()
            .FieldName.ShouldBe(MerchelloSearchFieldNames.MinPrice);

        capturedFacets.ShouldNotBeNull();
        capturedFacets.Count.ShouldBe(3);

        result.Facets.Single(f => f.Key == "productType").Values.Single().Label.ShouldBe("Footwear");
        result.Facets.Single(f => f.Key == "collection").Values.Single().Label.ShouldBe("Trail");

        // Global BestSelling uses IntegerSorter(SalesCount) directly on ISearcher
        await provider.SearchAsync(new SearchQuery
        {
            SortBy = SearchSortOptions.BestSelling,
            IncludeFacets = false
        });
        capturedSorters.ShouldNotBeNull();
        capturedSorters.First().ShouldBeOfType<IntegerSorter>()
            .FieldName.ShouldBe(MerchelloSearchFieldNames.SalesCount);
    }

    [Fact]
    public async Task RebuildIndex_AndContentChangeStrategy_ResetAndIndexOnlyPublishedNonNoIndexProducts()
    {
        var data = _fixture.CreateDataBuilder();
        var liveRoot = data.CreateProductRoot("Live Product");
        data.CreateProduct("Live Product V1", liveRoot, price: 30m);

        var draftRoot = data.CreateProductRoot("Draft Product");
        draftRoot.Status = ProductStatus.Draft;
        data.CreateProduct("Draft V1", draftRoot, price: 30m);

        var hiddenRoot = data.CreateProductRoot("Hidden Product");
        hiddenRoot.NoIndex = true;
        data.CreateProduct("Hidden V1", hiddenRoot, price: 30m);

        await data.SaveChangesAsync();

        var resetCalled = false;
        var indexedIds = new List<Guid>();

        var indexerMock = new Mock<IIndexer>();
        indexerMock.Setup(i => i.ResetAsync("Custom_Index", It.IsAny<CancellationToken>()))
            .Callback(() => resetCalled = true)
            .Returns(Task.CompletedTask);
        indexerMock.Setup(i => i.AddOrUpdateAsync(
                "Custom_Index",
                It.IsAny<Guid>(),
                UmbracoObjectTypes.Unknown,
                It.IsAny<IEnumerable<Variation>>(),
                It.IsAny<IEnumerable<IndexField>>(),
                null,
                It.IsAny<CancellationToken>()))
            .Callback<string, Guid, UmbracoObjectTypes, IEnumerable<Variation>, IEnumerable<IndexField>, ContentProtection?, CancellationToken>(
                (_, id, _, _, _, _, _) => indexedIds.Add(id))
            .Returns(Task.CompletedTask);

        var strategy = new MerchelloProductContentChangeStrategy(
            _fixture.GetService<IServiceScopeFactory>(),
            NullLogger<MerchelloProductContentChangeStrategy>.Instance);

        await strategy.RebuildAsync(
            new ContentIndexInfo("Custom_Index", [UmbracoObjectTypes.Unknown], indexerMock.Object),
            CancellationToken.None);

        resetCalled.ShouldBeTrue();
        indexedIds.ShouldBe([liveRoot.Id]);
    }

    [Fact]
    public async Task GetStatsAsync_MapsMetadataAndDegradesGracefullyWhenUnconfigured()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // 1. Unconfigured (no IIndexer registered) degrades cleanly
        var unconfigured = new UmbracoSearchProvider(
            scopeProvider,
            NullLogger<UmbracoSearchProvider>.Instance);
        var unconfiguredStats = await unconfigured.GetStatsAsync();
        unconfiguredStats.IsHealthy.ShouldBeFalse();
        unconfiguredStats.StatusMessage!.ShouldContain("AddSearchCore");

        // 2. Healthy metadata returned by IIndexer
        var indexerMock = new Mock<IIndexer>();
        indexerMock
            .Setup(i => i.GetMetadataAsync(MerchelloSearchConstants.DefaultIndexAlias, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IndexMetadata(42, HealthStatus.Healthy, "Examine"));
        var resolverMock = new Mock<IIndexerResolver>();
        resolverMock.Setup(r => r.GetIndexer(MerchelloSearchConstants.DefaultIndexAlias)).Returns(indexerMock.Object);

        var configured = new UmbracoSearchProvider(
            scopeProvider,
            NullLogger<UmbracoSearchProvider>.Instance,
            indexerResolver: resolverMock.Object);
        var stats = await configured.GetStatsAsync();

        stats.IsHealthy.ShouldBeTrue();
        stats.IndexedDocumentCount.ShouldBe(42);
        stats.StatusMessage!.ShouldContain("Examine");
    }

    [Fact]
    public void AssemblyManagerAddAssembly_AndAddMerchelloSearch_DiscoverProviderAndRegisterContentIndex()
    {
        var previousAssemblies = AssemblyManager.Assemblies.ToArray();
        try
        {
            AssemblyManager.SetAssemblies([typeof(MerchelloDbContext).Assembly]);
            AssemblyManager.AddAssembly(typeof(UmbracoSearchProvider).Assembly);

            var extensionManager = _fixture.GetService<ExtensionManager>();
            var searchProviderTypes = extensionManager.GetImplementations<ISearchProvider>(useCaching: false).ToList();
            searchProviderTypes.ShouldContain(typeof(UmbracoSearchProvider));
        }
        finally
        {
            AssemblyManager.SetAssemblies(previousAssemblies);
        }

        // Verify AddMerchelloSearch registers the content index with IndexOptions AND auto-configures Examine FieldOptions
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var builderMock = new Mock<IUmbracoBuilder>();
        builderMock.SetupGet(b => b.Services).Returns(services);
        builderMock.SetupGet(b => b.Config).Returns(config);

        builderMock.Object.AddMerchelloSearch(opts => opts.IndexAlias = "Merchello_Test_Products");

        using var sp = services.BuildServiceProvider();
        var indexOptions = sp.GetRequiredService<IOptions<SearchCoreIndexOptions>>().Value;
        var registrations = indexOptions.GetContentIndexRegistrations();
        registrations.ShouldContain(r => r.IndexAlias == "Merchello_Test_Products");

        var fieldOptions = sp.GetRequiredService<IOptions<FieldOptions>>().Value;
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.ProductTypeId && f.Facetable);
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.CollectionIds && f.Facetable);
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.FilterIds && f.Facetable);
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.StoreIds);
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.MinPrice && f.Sortable);
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.SalesCount && f.Sortable);
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.AverageRating && f.Sortable);
        fieldOptions.Fields.ShouldContain(f => f.PropertyName == MerchelloSearchFieldNames.LocalizedNames);
    }

    [Fact]
    public async Task RealExamineProvider_IndexesAndQueriesTranslatedMultiStoreProductsWithFacetsRangesAndSorts()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("EU Hub", "DE");
        var typeOuterwear = data.CreateProductType("Outerwear", "outerwear");
        var typeAccessories = data.CreateProductType("Accessories", "accessories");
        var winterColl = data.CreateProductCollection("Winter Gear");

        var jacketRoot = data.CreateProductRoot("Storm Shell Jacket", productType: typeOuterwear);
        jacketRoot.RootUrl = "storm-shell-jacket";
        jacketRoot.Description = "<p>Waterproof alpine shell</p>";
        jacketRoot.Collections.Add(winterColl);
        data.AddWarehouseToProductRoot(jacketRoot, warehouse);
        var jacketVar = data.CreateProduct("Storm Shell M", jacketRoot, price: 180m, isDefault: true);
        jacketVar.Sku = "STM-EXAM-M";
        data.CreateProductWarehouse(jacketVar, warehouse, stock: 10, trackStock: true);

        var beanieRoot = data.CreateProductRoot("Merino Ridge Beanie", productType: typeAccessories);
        beanieRoot.RootUrl = "merino-ridge-beanie";
        beanieRoot.Collections.Add(winterColl);
        data.AddWarehouseToProductRoot(beanieRoot, warehouse);
        var beanieVar = data.CreateProduct("Merino Ridge Beanie", beanieRoot, price: 45m, isDefault: true);
        beanieVar.Sku = "BNI-EXAM-01";
        data.CreateProductWarehouse(beanieVar, warehouse, stock: 15, trackStock: true);

        await data.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.ProductRootTranslations.Add(new ProductRootTranslation
                {
                    ProductRootId = jacketRoot.Id,
                    Culture = "de-DE",
                    RootName = "Sturm-Regenjacke",
                    RootUrl = "sturm-regenjacke",
                    Description = "<p>Wasserdichte Alpinjacke</p>"
                });
                db.ProductReviews.AddRange(
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = jacketRoot.Id,
                        Rating = 5,
                        AuthorName = "Anna",
                        AuthorEmail = "anna@example.com",
                        Title = "Super",
                        Body = "Top quality",
                        Status = ReviewStatus.Approved
                    },
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = beanieRoot.Id,
                        Rating = 3,
                        AuthorName = "Ben",
                        AuthorEmail = "ben@example.com",
                        Title = "Okay",
                        Body = "Warm enough",
                        Status = ReviewStatus.Approved
                    });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeRes = await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "de-examine-store",
            DisplayName = "DE Examine Store"
        });
        storeRes.Success.ShouldBeTrue();
        var deStore = storeRes.ResultObject!;
        (await multiStore.SetStoreProductsAsync(deStore.Id, true, [jacketRoot.Id])).Success.ShouldBeTrue();

        // Wire AddMerchelloSearch() to populate FieldOptions via ExamineSearchProviderRegistrationHelper
        const string indexAlias = "Merchello_RealExamine_Test";
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var builderMock = new Mock<IUmbracoBuilder>();
        builderMock.SetupGet(b => b.Services).Returns(services);
        builderMock.SetupGet(b => b.Config).Returns(config);
        builderMock.Object.AddMerchelloSearch(opts => opts.IndexAlias = indexAlias);

        using var sp = services.BuildServiceProvider();
        var fieldOptions = sp.GetRequiredService<IOptions<FieldOptions>>();

        // Configure a REAL Examine LuceneIndex using Umbraco.Cms.Search.Provider.Examine's ConfigureIndexOptions
        var configureType = typeof(FieldOptions).Assembly
            .GetType("Umbraco.Cms.Search.Provider.Examine.Configuration.ConfigureIndexOptions", throwOnError: true)!;
        var configureInstance = (IConfigureNamedOptions<LuceneDirectoryIndexOptions>)Activator.CreateInstance(
            configureType,
            fieldOptions,
            Options.Create(new ExamineSearchProviderSettings()))!;

        var luceneOpts = new LuceneDirectoryIndexOptions();
        configureInstance.Configure(indexAlias, luceneOpts);

        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-examine-test-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);

        try
        {
            using var luceneDir = FSDirectory.Open(new DirectoryInfo(tempDir));
            luceneOpts.DirectoryFactory = new GenericDirectoryFactory(_ => luceneDir);

            var optionsMonitorMock = new Mock<IOptionsMonitor<LuceneDirectoryIndexOptions>>();
            optionsMonitorMock.Setup(m => m.Get(indexAlias)).Returns(luceneOpts);
            optionsMonitorMock.SetupGet(m => m.CurrentValue).Returns(luceneOpts);

            using var luceneIndex = new SynchronousLuceneIndex(
                NullLoggerFactory.Instance,
                indexAlias,
                optionsMonitorMock.Object);

            var examineManagerMock = new Mock<IExamineManager>();
            IIndex? outIndex = luceneIndex;
            examineManagerMock.Setup(m => m.TryGetIndex(indexAlias, out outIndex)).Returns(true);
            examineManagerMock.SetupGet(m => m.Indexes).Returns([luceneIndex]);

            var activeIndexManagerMock = new Mock<IActiveIndexManager>();
            activeIndexManagerMock.Setup(m => m.ResolveActiveIndexName(indexAlias)).Returns(indexAlias);
            activeIndexManagerMock.Setup(m => m.ResolveShadowIndexName(indexAlias)).Returns(indexAlias);
            activeIndexManagerMock.Setup(m => m.IsRebuilding(indexAlias)).Returns(false);

            var realIndexer = new Indexer(examineManagerMock.Object, fieldOptions, activeIndexManagerMock.Object);
#pragma warning disable CS0618 // Examine 19 Searcher ctor requires IStopWordDetector (scheduled for removal in Umbraco 21)
            var realSearcher = new Searcher(
                examineManagerMock.Object,
                Options.Create(new SearcherOptions()),
                activeIndexManagerMock.Object,
                new StopWordDetector());
#pragma warning restore CS0618

            var indexerResolverMock = new Mock<IIndexerResolver>();
            indexerResolverMock.Setup(r => r.GetIndexer(indexAlias)).Returns(realIndexer);
            var searcherResolverMock = new Mock<ISearcherResolver>();
            searcherResolverMock.Setup(r => r.GetSearcher(indexAlias)).Returns(realSearcher);

            var provider = new UmbracoSearchProvider(
                scopeProvider,
                NullLogger<UmbracoSearchProvider>.Instance,
                indexerResolver: indexerResolverMock.Object,
                searcherResolver: searcherResolverMock.Object,
                multiStoreService: multiStore,
                options: Options.Create(new MerchelloSearchOptions { IndexAlias = indexAlias }));

            await provider.RebuildIndexAsync();

            // 1. German search on translated product returns TotalCount == 1 (NO 2x duplicate!) with localized Name & RootUrl + facet count 1
            var deResult = await provider.SearchAsync(new SearchQuery
            {
                Query = "Sturm-Regenjacke",
                Culture = "de-DE",
                IncludeFacets = true
            });
            deResult.TotalCount.ShouldBe(1);
            deResult.Hits.Count.ShouldBe(1);
            deResult.Hits[0].ProductRootId.ShouldBe(jacketRoot.Id);
            deResult.Hits[0].Name.ShouldBe("Sturm-Regenjacke");
            deResult.Hits[0].RootUrl.ShouldBe("sturm-regenjacke");
            deResult.Facets.Single(f => f.Key == "productType").Values.Single().Count.ShouldBe(1);
            deResult.Facets.Single(f => f.Key == "collection").Values.Single().Count.ShouldBe(1);

            // 2. Multi-store catalog restriction via StoreIds keyword filter isolates DE Store cleanly
            var storeResult = await provider.SearchAsync(new SearchQuery
            {
                StoreId = deStore.Id,
                IncludeFacets = true
            });
            storeResult.TotalCount.ShouldBe(1);
            storeResult.Hits.Single().ProductRootId.ShouldBe(jacketRoot.Id);

            // 3. Decimal range filter & numeric sorting work natively in Examine
            var rangeResult = await provider.SearchAsync(new SearchQuery
            {
                MinPrice = 100m,
                MaxPrice = 200m
            });
            rangeResult.TotalCount.ShouldBe(1);
            rangeResult.Hits.Single().ProductRootId.ShouldBe(jacketRoot.Id);

            var priceAsc = await provider.SearchAsync(new SearchQuery { SortBy = SearchSortOptions.PriceAsc });
            priceAsc.Hits.Select(h => h.ProductRootId).ShouldBe([beanieRoot.Id, jacketRoot.Id]);

            var ratingSort = await provider.SearchAsync(new SearchQuery { SortBy = SearchSortOptions.Rating });
            ratingSort.Hits.Select(h => h.ProductRootId).ShouldBe([jacketRoot.Id, beanieRoot.Id]);

            // 4. SuggestAsync returns localized German name
            var suggestions = await provider.SuggestAsync("Sturm", maxResults: 5, culture: "de-DE");
            suggestions.ShouldContain("Sturm-Regenjacke");

            // 5. GetStatsAsync reports healthy index with 2 documents and populated rebuild timestamp
            var stats = await provider.GetStatsAsync();
            stats.IsHealthy.ShouldBeTrue();
            stats.IndexedDocumentCount.ShouldBe(2);
            stats.LastRebuiltUtc.ShouldNotBeNull();
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(tempDir))
                {
                    System.IO.Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup lock contention on Windows
            }
        }
    }

    private sealed class SynchronousLuceneIndex : LuceneIndex
    {
        public SynchronousLuceneIndex(
            Microsoft.Extensions.Logging.ILoggerFactory loggerFactory,
            string name,
            IOptionsMonitor<LuceneDirectoryIndexOptions> indexOptions)
            : base(loggerFactory, name, indexOptions)
        {
            RunAsync = false;
        }
    }
}
