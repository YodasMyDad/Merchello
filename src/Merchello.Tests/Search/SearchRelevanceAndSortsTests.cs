using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Localization.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Search.Handlers;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Search;

[Collection("Integration Tests")]
public class SearchRelevanceAndSortsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SearchRelevanceAndSortsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task DatabaseSearchProvider_Beyond2000Products_FindsAndRanksMatchesWithoutTruncation()
    {
        var data = _fixture.CreateDataBuilder();
        var taxGroup = data.CreateTaxGroup("Standard", 20m);
        var productType = data.CreateProductType("Apparel", "apparel");
        await data.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // Seed 2,050 products alphabetically before "Zebra Merino Hoodie" so any 2,000-row cap would drop it.
        var targetRootId = Guid.NewGuid();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var roots = new List<ProductRoot>(2051);
                var variants = new List<Product>(2051);
                var baseDate = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

                for (var i = 0; i < 2050; i++)
                {
                    var rootId = Guid.NewGuid();
                    roots.Add(new ProductRoot
                    {
                        Id = rootId,
                        RootName = $"AAA Catalog Item {i:D4}",
                        RootUrl = $"aaa-catalog-item-{i:D4}",
                        TaxGroupId = taxGroup.Id,
                        ProductTypeId = productType.Id,
                        Status = ProductStatus.Active
                    });
                    variants.Add(new Product
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = rootId,
                        Name = $"AAA Catalog Item {i:D4}",
                        Sku = $"AAA-{i:D4}",
                        Price = 25m + (i % 50),
                        Default = true,
                        AvailableForPurchase = true,
                        CanPurchase = true,
                        DateCreated = baseDate.AddMinutes(i),
                        DateUpdated = baseDate.AddMinutes(i)
                    });
                }

                roots.Add(new ProductRoot
                {
                    Id = targetRootId,
                    RootName = "Zebra Merino Hoodie",
                    RootUrl = "zebra-merino-hoodie",
                    TaxGroupId = taxGroup.Id,
                    ProductTypeId = productType.Id,
                    Status = ProductStatus.Active
                });
                variants.Add(new Product
                {
                    Id = Guid.NewGuid(),
                    ProductRootId = targetRootId,
                    Name = "Zebra Merino Hoodie",
                    Sku = "ZEB-HOODIE-01",
                    Price = 89m,
                    Default = true,
                    AvailableForPurchase = true,
                    CanPurchase = true,
                    DateCreated = baseDate.AddDays(5),
                    DateUpdated = baseDate.AddDays(5)
                });

                db.RootProducts.AddRange(roots);
                db.Products.AddRange(variants);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var provider = new DatabaseSearchProvider(scopeProvider);

        // Exact + plural stemmed query past alphabetical index 2,000
        var result = await provider.SearchAsync(new SearchQuery
        {
            Query = "zebra hoodies",
            Page = 1,
            PageSize = 10,
            IncludeFacets = false
        });

        result.TotalCount.ShouldBe(1);
        result.Hits.Single().ProductRootId.ShouldBe(targetRootId);
        result.Hits.Single().Name.ShouldBe("Zebra Merino Hoodie");

        // Price-desc over >2,000 catalog must also find the highest-priced item ("Zebra Merino Hoodie" @ 89m > max 74m)
        var priceDesc = await provider.SearchAsync(new SearchQuery
        {
            SortBy = SearchSortOptions.PriceDesc,
            Page = 1,
            PageSize = 5,
            IncludeFacets = false
        });
        priceDesc.TotalCount.ShouldBe(2051);
        priceDesc.Hits.First().ProductRootId.ShouldBe(targetRootId);
    }

    [Fact]
    public async Task BuiltInSearchProviders_StopWordsStemmingAndFuzzyTypos_ReturnExpectedResults()
    {
        var data = _fixture.CreateDataBuilder();
        var productType = data.CreateProductType("Outdoor", "outdoor");

        var hoodieRoot = data.CreateProductRoot("Classic Trail Hoodie", productType: productType);
        hoodieRoot.Vendor = "SummitWorks";
        var hoodieVar = data.CreateProduct("Classic Trail Hoodie M", hoodieRoot, price: 75m);
        hoodieVar.Sku = "SKU-1001";

        var accessoryRoot = data.CreateProductRoot("Travel Accessory Pouch", productType: productType);
        var accessoryVar = data.CreateProduct("Travel Accessory Pouch", accessoryRoot, price: 24m);
        accessoryVar.Sku = "SKU-1002";

        var scarfRoot = data.CreateProductRoot("Merino Wool Scarf", productType: productType);
        var scarfVar = data.CreateProduct("Merino Wool Scarf", scarfRoot, price: 42m);
        scarfVar.Sku = "SKU-1003";

        var dressRoot = data.CreateProductRoot("Summer Linen Dress", productType: productType);
        var dressVar = data.CreateProduct("Summer Linen Dress", dressRoot, price: 68m);
        dressVar.Sku = "SKU-1004";

        var jacketRoot = data.CreateProductRoot("Alpine Storm Jacket", productType: productType);
        var jacketVar = data.CreateProduct("Alpine Storm Jacket", jacketRoot, price: 140m);
        jacketVar.Sku = "SKU-1005";

        var runRoot = data.CreateProductRoot("Trail Run Shorts", productType: productType);
        var runVar = data.CreateProduct("Trail Run Shorts", runRoot, price: 45m);
        runVar.Sku = "SKU-1006";

        await data.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var dbProvider = new DatabaseSearchProvider(scopeProvider);
        using var luceneProvider = new LuceneSearchProvider(scopeProvider);
        await luceneProvider.RebuildIndexAsync();

        ISearchProvider[] providers = [dbProvider, luceneProvider];

        foreach (var provider in providers)
        {
            // 1. Stop-word stripping + plural stemming ("hoodies for the trail" -> "Classic Trail Hoodie")
            var stopWordResult = await provider.SearchAsync(new SearchQuery { Query = "hoodies for the trail" });
            stopWordResult.Hits.Select(h => h.ProductRootId).ShouldContain(hoodieRoot.Id);
            stopWordResult.Hits.First().ProductRootId.ShouldBe(hoodieRoot.Id);

            // 2. Stemming pairs
            (await provider.SearchAsync(new SearchQuery { Query = "hoodies" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(hoodieRoot.Id);
            (await provider.SearchAsync(new SearchQuery { Query = "accessories" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(accessoryRoot.Id);
            (await provider.SearchAsync(new SearchQuery { Query = "scarves" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(scarfRoot.Id);
            (await provider.SearchAsync(new SearchQuery { Query = "dresses" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(dressRoot.Id);
            (await provider.SearchAsync(new SearchQuery { Query = "running" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(runRoot.Id);

            // 3. Fuzzy typo tolerance (adjacent transposition & substitution)
            (await provider.SearchAsync(new SearchQuery { Query = "hoddie" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(hoodieRoot.Id);
            (await provider.SearchAsync(new SearchQuery { Query = "jakcet" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(jacketRoot.Id);
            (await provider.SearchAsync(new SearchQuery { Query = "mernio" }))
                .Hits.Select(h => h.ProductRootId).ShouldContain(scarfRoot.Id);

            // 4. Numeric SKU must NOT fuzzy-match a neighboring SKU
            var skuExact = await provider.SearchAsync(new SearchQuery { Query = "SKU-1001" });
            skuExact.TotalCount.ShouldBe(1);
            skuExact.Hits.Single().ProductRootId.ShouldBe(hoodieRoot.Id);

            var skuMissing = await provider.SearchAsync(new SearchQuery { Query = "SKU-9999" });
            skuMissing.TotalCount.ShouldBe(0);

            // 5. Punctuation-only query returns 0 hits
            var punct = await provider.SearchAsync(new SearchQuery { Query = "!!!" });
            punct.TotalCount.ShouldBe(0);

            // 6. Pure stop-word query does not crash
            var onlyStopWords = await provider.SearchAsync(new SearchQuery { Query = "the" });
            onlyStopWords.ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task BuiltInSearchProviders_AndStorefrontCatalog_SupportMerchandisingSorts()
    {
        var data = _fixture.CreateDataBuilder();
        var productType = data.CreateProductType("Bags", "bags");
        var featuredCollection = data.CreateProductCollection("Featured Gear");
        var warehouse = data.CreateWarehouse("Main WH", "GB");

        // Product A: oldest, lowest featured order (1), moderate sales (2), 5.0 avg rating (2 approved reviews)
        var prodA = data.CreateProductRoot("Alpine Pack A", productType: productType);
        prodA.Collections.Add(featuredCollection);
        var varA = data.CreateProduct("Alpine Pack A", prodA, price: 90m);
        varA.Sku = "PACK-A";
        varA.DateCreated = new DateTime(2024, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        data.CreateProductWarehouse(varA, warehouse, stock: 10);

        // Product B: middle date, featured order (3), highest sales (15), 3.0 avg rating (1 approved + 1 pending 5-star ignored)
        var prodB = data.CreateProductRoot("Alpine Pack B", productType: productType);
        prodB.Collections.Add(featuredCollection);
        var varB = data.CreateProduct("Alpine Pack B", prodB, price: 70m);
        varB.Sku = "PACK-B";
        varB.DateCreated = new DateTime(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        data.CreateProductWarehouse(varB, warehouse, stock: 10);

        // Product C: newest, featured order (2), zero sales, zero reviews (upgrade/legacy null-rating safety!)
        var prodC = data.CreateProductRoot("Alpine Pack C", productType: productType);
        prodC.Collections.Add(featuredCollection);
        var varC = data.CreateProduct("Alpine Pack C", prodC, price: 110m);
        varC.Sku = "PACK-C";
        varC.DateCreated = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        data.CreateProductWarehouse(varC, warehouse, stock: 10);

        // Create completed orders driving bestselling counts + a cancelled order that must be ignored
        var customer = data.CreateCustomer("buyer@example.com", "Alex", "Buyer");
        var completedInvoice = data.CreateInvoice("buyer@example.com", 1200m, customer);
        var completedOrder = data.CreateOrder(completedInvoice, warehouse, status: OrderStatus.Completed);
        data.CreateLineItem(completedOrder, varB, quantity: 15);
        data.CreateLineItem(completedOrder, varA, quantity: 2);

        var cancelledInvoice = data.CreateInvoice("buyer@example.com", 500m, customer);
        cancelledInvoice.IsCancelled = true;
        var cancelledOrder = data.CreateOrder(cancelledInvoice, warehouse, status: OrderStatus.Completed);
        data.CreateLineItem(cancelledOrder, varC, quantity: 99);

        await data.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // Seed collection sort orders (featured: A=1, C=2, B=3) and reviews
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var links = db.ProductRootCollections
                    .Where(prc => prc.CollectionId == featuredCollection.Id)
                    .ToList();
                links.Single(l => l.ProductRootId == prodA.Id).SortOrder = 1;
                links.Single(l => l.ProductRootId == prodC.Id).SortOrder = 2;
                links.Single(l => l.ProductRootId == prodB.Id).SortOrder = 3;

                db.ProductReviews.AddRange(
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = prodA.Id,
                        Rating = 5,
                        AuthorName = "Reviewer 1",
                        AuthorEmail = "r1@example.com",
                        Title = "Great",
                        Body = "Loved it",
                        Status = ReviewStatus.Approved
                    },
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = prodA.Id,
                        Rating = 5,
                        AuthorName = "Reviewer 2",
                        AuthorEmail = "r2@example.com",
                        Title = "Superb",
                        Body = "Awesome",
                        Status = ReviewStatus.Approved
                    },
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = prodB.Id,
                        Rating = 3,
                        AuthorName = "Reviewer 3",
                        AuthorEmail = "r3@example.com",
                        Title = "Okay",
                        Body = "Fine",
                        Status = ReviewStatus.Approved
                    },
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = prodB.Id,
                        Rating = 5,
                        AuthorName = "Pending Reviewer",
                        AuthorEmail = "p@example.com",
                        Title = "Pending",
                        Body = "Not approved yet",
                        Status = ReviewStatus.Pending
                    });

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var dbProvider = new DatabaseSearchProvider(scopeProvider);
        using var luceneProvider = new LuceneSearchProvider(scopeProvider);
        await luceneProvider.RebuildIndexAsync();

        foreach (ISearchProvider provider in new ISearchProvider[] { dbProvider, luceneProvider })
        {
            var bestSelling = await provider.SearchAsync(new SearchQuery { SortBy = SearchSortOptions.BestSelling });
            bestSelling.Hits.Select(h => h.ProductRootId).ShouldBe([prodB.Id, prodA.Id, prodC.Id]);

            var newest = await provider.SearchAsync(new SearchQuery { SortBy = SearchSortOptions.Newest });
            newest.Hits.Select(h => h.ProductRootId).ShouldBe([prodC.Id, prodB.Id, prodA.Id]);

            var oldest = await provider.SearchAsync(new SearchQuery { SortBy = SearchSortOptions.Oldest });
            oldest.Hits.Select(h => h.ProductRootId).ShouldBe([prodA.Id, prodB.Id, prodC.Id]);

            var featured = await provider.SearchAsync(new SearchQuery
            {
                CollectionIds = [featuredCollection.Id],
                SortBy = SearchSortOptions.Featured
            });
            featured.Hits.Select(h => h.ProductRootId).ShouldBe([prodA.Id, prodC.Id, prodB.Id]);

            var rating = await provider.SearchAsync(new SearchQuery { SortBy = SearchSortOptions.Rating });
            rating.Hits.Select(h => h.ProductRootId).ShouldBe([prodA.Id, prodB.Id, prodC.Id]);
            rating.Hits[0].AverageRating.ShouldBe(5.0);
            rating.Hits[0].ReviewCount.ShouldBe(2);
            rating.Hits[1].AverageRating.ShouldBe(3.0);
            rating.Hits[1].ReviewCount.ShouldBe(1);
            rating.Hits[2].AverageRating.ShouldBeNull();
            rating.Hits[2].ReviewCount.ShouldBe(0);
        }

        // Also verify StorefrontCatalogService.GetProductsAsync supports rating & featured sorts
        var storefrontCatalog = _fixture.GetService<IStorefrontCatalogService>();
        var catalogByRating = await storefrontCatalog.GetProductsAsync(new CatalogQueryParameters
        {
            SortBy = "rating",
            Page = 1,
            PageSize = 10
        });
        catalogByRating.Items.Select(i => i.Id).ShouldBe([prodA.Id, prodB.Id, prodC.Id]);

        var catalogByFeatured = await storefrontCatalog.GetProductsAsync(new CatalogQueryParameters
        {
            CollectionId = featuredCollection.Id,
            SortBy = "featured",
            Page = 1,
            PageSize = 10
        });
        catalogByFeatured.Items.Select(i => i.Id).ShouldBe([prodA.Id, prodC.Id, prodB.Id]);
    }

    [Fact]
    public async Task SearchIndexNotificationHandler_ReindexesOnReviewApprovedAndOrderCompleted()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Notify WH", "GB");
        var root = data.CreateProductRoot("Signal Jacket");
        var variant = data.CreateProduct("Signal Jacket L", root, price: 120m);
        var customer = data.CreateCustomer("order@example.com", "Sam", "Lee");
        var invoice = data.CreateInvoice("order@example.com", 120m, customer);
        var order = data.CreateOrder(invoice, warehouse, status: OrderStatus.Completed);
        data.CreateLineItem(order, variant, quantity: 1);
        await data.SaveChangesAsync();

        var indexedIds = new List<Guid>();
        var searchServiceMock = new Mock<IProductSearchService>();
        searchServiceMock
            .Setup(s => s.IndexProductAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, CancellationToken>((id, _) => indexedIds.Add(id))
            .Returns(Task.CompletedTask);

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var handler = new SearchIndexNotificationHandler(
            searchServiceMock.Object,
            NullLogger<SearchIndexNotificationHandler>.Instance,
            scopeProvider);

        // 1. Approved review re-indexes the product root
        var review = new ProductReview
        {
            Id = Guid.NewGuid(),
            ProductRootId = root.Id,
            Rating = 5,
            Status = ReviewStatus.Approved
        };
        await handler.HandleAsync(new ReviewApprovedNotification(review), CancellationToken.None);
        indexedIds.ShouldBe([root.Id]);

        // 2. Non-completed status transition (Pending -> Processing) does NOT trigger re-index
        indexedIds.Clear();
        await handler.HandleAsync(
            new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Processing),
            CancellationToken.None);
        indexedIds.ShouldBeEmpty();

        // 3. Entering OrderStatus.Completed re-indexes affected product roots
        await handler.HandleAsync(
            new OrderStatusChangedNotification(order, OrderStatus.Shipped, OrderStatus.Completed),
            CancellationToken.None);
        indexedIds.ShouldBe([root.Id]);

        // 4. Un-approving an Approved review re-indexes the product root (Pending -> Rejected does NOT)
        indexedIds.Clear();
        await handler.HandleAsync(
            new ReviewStatusChangedNotification(review, ReviewStatus.Pending, ReviewStatus.Rejected),
            CancellationToken.None);
        indexedIds.ShouldBeEmpty();

        await handler.HandleAsync(
            new ReviewStatusChangedNotification(review, ReviewStatus.Approved, ReviewStatus.Rejected),
            CancellationToken.None);
        indexedIds.ShouldBe([root.Id]);

        // 5. Deleting an Approved review re-indexes the product root (deleting Pending does NOT)
        indexedIds.Clear();
        await handler.HandleAsync(
            new ReviewDeletedNotification(review.Id, root.Id, ReviewStatus.Pending),
            CancellationToken.None);
        indexedIds.ShouldBeEmpty();

        await handler.HandleAsync(
            new ReviewDeletedNotification(review.Id, root.Id, ReviewStatus.Approved),
            CancellationToken.None);
        indexedIds.ShouldBe([root.Id]);

        // 6. Invoice cancellation and deletion re-index affected product roots
        indexedIds.Clear();
        await handler.HandleAsync(
            new InvoiceCancelledNotification(invoice, "Cancelled by test", 1),
            CancellationToken.None);
        indexedIds.ShouldBe([root.Id]);

        indexedIds.Clear();
        await handler.HandleAsync(
            new InvoiceDeletedNotification(invoice),
            CancellationToken.None);
        indexedIds.ShouldBe([root.Id]);
    }

    [Fact]
    public async Task BuiltInSearchProviders_IsolateMultiStoreSalesAndRatings_PreserveNonEnglishStopWords_AndLocalizeSuggestions()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Multi WH", "GB");
        var productType = data.CreateProductType("Apparel", "apparel");

        var prodA = data.CreateProductRoot("Nordic Wool Coat", productType: productType);
        var varA = data.CreateProduct("Nordic Wool Coat M", prodA, price: 120m);
        varA.Sku = "NRD-A";
        data.CreateProductWarehouse(varA, warehouse, stock: 10);

        var prodB = data.CreateProductRoot("Die Kunst Jacket", productType: productType);
        var varB = data.CreateProduct("Die Kunst Jacket M", prodB, price: 110m);
        varB.Sku = "NRD-B";
        data.CreateProductWarehouse(varB, warehouse, stock: 10);

        await data.SaveChangesAsync();

        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var store1Res = await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "metrics-store-1",
            DisplayName = "Metrics Store 1"
        });
        var store2Res = await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "metrics-store-2",
            DisplayName = "Metrics Store 2"
        });
        var store1 = store1Res.ResultObject!;
        var store2 = store2Res.ResultObject!;

        // Store 1: prodA has 20 sales + 5★; Store 2: prodB has 30 sales + 5★ (prodA has 1 sale + 2★)
        var customer = data.CreateCustomer("multi-sales@example.com", "Alex", "Sales");
        var inv1 = data.CreateInvoice("multi-sales@example.com", 2400m, customer);
        inv1.StoreId = store1.Id;
        var ord1 = data.CreateOrder(inv1, warehouse, status: OrderStatus.Completed);
        ord1.StoreId = store1.Id;
        data.CreateLineItem(ord1, varA, quantity: 20);

        var inv2 = data.CreateInvoice("multi-sales@example.com", 3420m, customer);
        inv2.StoreId = store2.Id;
        var ord2 = data.CreateOrder(inv2, warehouse, status: OrderStatus.Completed);
        ord2.StoreId = store2.Id;
        data.CreateLineItem(ord2, varB, quantity: 30);
        data.CreateLineItem(ord2, varA, quantity: 1);

        await data.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.ProductRootTranslations.Add(new ProductRootTranslation
                {
                    ProductRootId = prodA.Id,
                    Culture = "de-DE",
                    RootName = "Nordischer Wollmantel"
                });
                db.ProductReviews.AddRange(
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        StoreId = store1.Id,
                        ProductRootId = prodA.Id,
                        Rating = 5,
                        AuthorName = "S1 Reviewer",
                        AuthorEmail = "s1@example.com",
                        Title = "Great",
                        Body = "Loved it",
                        Status = ReviewStatus.Approved
                    },
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        StoreId = store2.Id,
                        ProductRootId = prodB.Id,
                        Rating = 5,
                        AuthorName = "S2 Reviewer B",
                        AuthorEmail = "s2b@example.com",
                        Title = "Great",
                        Body = "Loved it",
                        Status = ReviewStatus.Approved
                    },
                    new ProductReview
                    {
                        Id = Guid.NewGuid(),
                        StoreId = store2.Id,
                        ProductRootId = prodA.Id,
                        Rating = 2,
                        AuthorName = "S2 Reviewer A",
                        AuthorEmail = "s2a@example.com",
                        Title = "Meh",
                        Body = "Too thin",
                        Status = ReviewStatus.Approved
                    });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var dbProvider = new DatabaseSearchProvider(scopeProvider, multiStore);
        using var luceneProvider = new LuceneSearchProvider(scopeProvider, multiStore);
        await luceneProvider.RebuildIndexAsync();

        foreach (ISearchProvider provider in new ISearchProvider[] { dbProvider, luceneProvider })
        {
            // Store 1 BestSelling puts prodA first; Store 2 BestSelling puts prodB first!
            var s1Sales = await provider.SearchAsync(new SearchQuery { StoreId = store1.Id, SortBy = SearchSortOptions.BestSelling });
            s1Sales.Hits.First().ProductRootId.ShouldBe(prodA.Id);

            var s2Sales = await provider.SearchAsync(new SearchQuery { StoreId = store2.Id, SortBy = SearchSortOptions.BestSelling });
            s2Sales.Hits.First().ProductRootId.ShouldBe(prodB.Id);

            // Store 1 Rating puts prodA first (5★); Store 2 Rating puts prodB first (5★ vs 2★)!
            var s1Rating = await provider.SearchAsync(new SearchQuery { StoreId = store1.Id, SortBy = SearchSortOptions.Rating });
            s1Rating.Hits.First().ProductRootId.ShouldBe(prodA.Id);

            var s2Rating = await provider.SearchAsync(new SearchQuery { StoreId = store2.Id, SortBy = SearchSortOptions.Rating });
            s2Rating.Hits.First().ProductRootId.ShouldBe(prodB.Id);
            s2Rating.Hits.First().AverageRating.ShouldBe(5.0);
        }

        // Non-English stop-word check: English "the" is skipped for en-US, while German "die" is preserved for de-DE
        SearchTextAnalyzer.AnalyzeQuery("the coat", "en-US").Select(t => t.Raw).ShouldBe(["coat"]);
        SearchTextAnalyzer.AnalyzeQuery("die kunst", "de-DE").Select(t => t.Raw).ShouldBe(["die", "kunst"]);

        // Localized SuggestAsync returns German name (without duplicating default English name for same root)
        var suggestions = await dbProvider.SuggestAsync("Nordic", maxResults: 5, culture: "de-DE");
        suggestions.ShouldBe(["Nordischer Wollmantel"]);
    }
}
