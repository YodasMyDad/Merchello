using System.Xml.Linq;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Seo;

[Collection("Integration Tests")]
public class ProductSitemapServiceTests : IClassFixture<ServiceTestFixture>
{
    private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private static readonly XNamespace XhtmlNs = "http://www.w3.org/1999/xhtml";

    private readonly ServiceTestFixture _fixture;
    private readonly IProductSitemapService _sitemapService;
    private readonly IStoreContext _storeContext;
    private readonly IMerchelloMultiStoreService _multiStoreService;

    public ProductSitemapServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _sitemapService = fixture.GetService<IProductSitemapService>();
        _storeContext = fixture.GetService<IStoreContext>();
        _multiStoreService = fixture.GetService<IMerchelloMultiStoreService>();
    }

    [Fact]
    public async Task GetSitemapAndSummary_ExcludesDraftArchivedScheduledNoIndexAndEmptyUrl_AndRendersHreflang()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods");

        // 1. Active product with Unicode slug + Danish translation
        var active = builder.CreateProductRoot("Blå Jakke", taxGroup: taxGroup, productType: productType);
        active.RootUrl = "produkter/blå-jakke";
        active.Status = ProductStatus.Active;
        builder.CreateProduct("Blå Jakke - M", active, price: 80m);

        // 2. Draft product -> excluded
        var draft = builder.CreateProductRoot("Draft Item", taxGroup: taxGroup, productType: productType);
        draft.RootUrl = "draft-item";
        draft.Status = ProductStatus.Draft;
        builder.CreateProduct("Draft Item", draft, price: 20m);

        // 3. Archived product -> excluded
        var archived = builder.CreateProductRoot("Archived Item", taxGroup: taxGroup, productType: productType);
        archived.RootUrl = "archived-item";
        archived.Status = ProductStatus.Archived;
        builder.CreateProduct("Archived Item", archived, price: 20m);

        // 4. Active + NoIndex -> excluded
        var noIndex = builder.CreateProductRoot("Hidden Item", taxGroup: taxGroup, productType: productType);
        noIndex.RootUrl = "hidden-item";
        noIndex.Status = ProductStatus.Active;
        noIndex.NoIndex = true;
        builder.CreateProduct("Hidden Item", noIndex, price: 20m);

        // 5. Active + Future PublishAtUtc -> excluded (scheduled)
        var futureScheduled = builder.CreateProductRoot("Future Launch", taxGroup: taxGroup, productType: productType);
        futureScheduled.RootUrl = "future-launch";
        futureScheduled.Status = ProductStatus.Active;
        futureScheduled.PublishAtUtc = DateTime.UtcNow.AddDays(5);
        builder.CreateProduct("Future Launch", futureScheduled, price: 20m);

        // 6. Active + Empty RootUrl -> excluded (missing URL)
        var missingUrl = builder.CreateProductRoot("No Slug", taxGroup: taxGroup, productType: productType);
        missingUrl.RootUrl = "   ";
        missingUrl.Status = ProductStatus.Active;
        builder.CreateProduct("No Slug", missingUrl, price: 20m);

        // Add Danish translation for the active product
        _fixture.DbContext.ProductRootTranslations.Add(new ProductRootTranslation
        {
            ProductRootId = active.Id,
            Culture = "da-DK",
            RootName = "Blå Vinterjakke",
            RootUrl = "da/blå-vinterjakke",
            DateUpdatedUtc = DateTime.UtcNow
        });

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // ServiceTestFixture sets canonical Store.WebsiteUrl = "https://test.example.com"
        var summary = await _sitemapService.GetSitemapSummaryAsync("https://shop.example.com");
        summary.SitemapUrl.ShouldBe("https://test.example.com/sitemap-products.xml");
        summary.IndexedProductCount.ShouldBe(1);
        summary.TotalUrlCount.ShouldBe(2); // default + da-DK
        summary.ExcludedDraftOrArchivedCount.ShouldBe(2);
        summary.ExcludedNoIndexCount.ShouldBe(1);
        summary.ExcludedScheduledCount.ShouldBe(1);
        summary.ExcludedMissingUrlCount.ShouldBe(1);
        summary.IsIndexPaginated.ShouldBeFalse();

        var sitemap = await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
        {
            RequestBaseUrl = "https://shop.example.com"
        });
        sitemap.ShouldNotBeNull();
        sitemap.IsSitemapIndex.ShouldBeFalse();
        sitemap.UrlCount.ShouldBe(2);
        sitemap.ETag.ShouldNotBeNullOrWhiteSpace();

        var doc = XDocument.Parse(sitemap.Xml);
        doc.Root!.Name.ShouldBe(SitemapNs + "urlset");

        var locs = doc.Root.Elements(SitemapNs + "url")
            .Select(u => u.Element(SitemapNs + "loc")!.Value)
            .ToList();
        locs.ShouldContain("https://test.example.com/produkter/bl%C3%A5-jakke");
        locs.ShouldContain("https://test.example.com/da/bl%C3%A5-vinterjakke");
        locs.ShouldNotContain(l => l.Contains("draft-item") || l.Contains("archived-item") || l.Contains("hidden-item") || l.Contains("future-launch"));

        // Verify xhtml:link hreflang alternates + x-default
        var firstUrl = doc.Root.Elements(SitemapNs + "url").First();
        var hreflangs = firstUrl.Elements(XhtmlNs + "link")
            .Select(x => x.Attribute("hreflang")?.Value?.ToLowerInvariant())
            .ToList();
        hreflangs.ShouldContain("da-dk");
        hreflangs.ShouldContain("x-default");
    }

    [Fact]
    public async Task GetSitemapAsync_WhenUrlsExceedMaxPerSitemap_EmitsSitemapIndexAndChildPages()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods");

        for (var i = 1; i <= 5; i++)
        {
            var root = builder.CreateProductRoot($"Product {i}", taxGroup: taxGroup, productType: productType);
            root.RootUrl = $"product-{i}";
            root.Status = ProductStatus.Active;
            builder.CreateProduct($"Product {i}", root, price: 10m * i);
        }
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Root sitemap becomes a <sitemapindex> pointing to 3 pages (2 + 2 + 1)
        var index = await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
        {
            RequestBaseUrl = "https://shop.example.com",
            MaxUrlsPerSitemap = 2
        });
        index.ShouldNotBeNull();
        index.IsSitemapIndex.ShouldBeTrue();
        index.TotalPages.ShouldBe(3);

        var indexDoc = XDocument.Parse(index.Xml);
        indexDoc.Root!.Name.ShouldBe(SitemapNs + "sitemapindex");
        var childLocs = indexDoc.Root.Elements(SitemapNs + "sitemap")
            .Select(s => s.Element(SitemapNs + "loc")!.Value)
            .ToList();
        childLocs.ShouldBe([
            "https://test.example.com/sitemap-products-1.xml",
            "https://test.example.com/sitemap-products-2.xml",
            "https://test.example.com/sitemap-products-3.xml"
        ]);

        // Child pages return exact slices
        var page1 = await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
        {
            RequestBaseUrl = "https://shop.example.com",
            Page = 1,
            MaxUrlsPerSitemap = 2
        });
        page1.ShouldNotBeNull();
        page1.IsSitemapIndex.ShouldBeFalse();
        page1.UrlCount.ShouldBe(2);

        var page3 = await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
        {
            RequestBaseUrl = "https://shop.example.com",
            Page = 3,
            MaxUrlsPerSitemap = 2
        });
        page3.ShouldNotBeNull();
        page3.UrlCount.ShouldBe(1);

        // Out-of-range pages return null (404)
        (await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
        {
            RequestBaseUrl = "https://shop.example.com",
            Page = 0,
            MaxUrlsPerSitemap = 2
        })).ShouldBeNull();

        (await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
        {
            RequestBaseUrl = "https://shop.example.com",
            Page = 4,
            MaxUrlsPerSitemap = 2
        })).ShouldBeNull();
    }

    [Fact]
    public async Task GetSitemapAsync_RespectsMultiStorePathPrefixAndCatalogRestriction()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods");

        var globalProduct = builder.CreateProductRoot("Global Hat", taxGroup: taxGroup, productType: productType);
        globalProduct.RootUrl = "global-hat";
        globalProduct.Status = ProductStatus.Active;
        builder.CreateProduct("Global Hat", globalProduct, price: 25m);

        var ukProduct = builder.CreateProductRoot("UK Scarf", taxGroup: taxGroup, productType: productType);
        ukProduct.RootUrl = "uk-scarf";
        ukProduct.Status = ProductStatus.Active;
        builder.CreateProduct("UK Scarf", ukProduct, price: 35m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var ukStoreResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk",
            DisplayName = "UK Store",
            StoreCurrencyCode = "GBP"
        });
        ukStoreResult.Success.ShouldBeTrue();
        var ukStore = ukStoreResult.ResultObject!;

        (await _multiStoreService.SetStoreDomainsAsync(ukStore.Id,
        [
            new StoreDomainInput
            {
                Hostname = "shop.example.com",
                PathPrefix = "/uk",
                IsPrimary = true
            }
        ])).Success.ShouldBeTrue();

        // Assign ONLY ukProduct to the UK store with catalog restriction enabled
        (await _multiStoreService.SetStoreProductsAsync(
            ukStore.Id,
            restrictCatalogToAssignedProducts: true,
            [ukProduct.Id])).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        using (_storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var summary = await _sitemapService.GetSitemapSummaryAsync("https://shop.example.com");
            summary.SitemapUrl.ShouldBe("https://shop.example.com/uk/sitemap-products.xml");
            summary.StorePathPrefix.ShouldBe("/uk");
            summary.IndexedProductCount.ShouldBe(1);

            var sitemap = await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
            {
                RequestBaseUrl = "https://shop.example.com"
            });
            sitemap.ShouldNotBeNull();
            sitemap.Xml.ShouldContain("https://shop.example.com/uk/uk-scarf");
            sitemap.Xml.ShouldNotContain("global-hat");
        }
    }

    [Fact]
    public async Task GetSitemapAsync_AllStoresScopeDoesNotPoisonSingleStoreCache_AndWildcardHostPreservesPathPrefix()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods");

        var storeAProduct = builder.CreateProductRoot("Store A Coat", taxGroup: taxGroup, productType: productType);
        storeAProduct.RootUrl = "store-a-coat";
        storeAProduct.Status = ProductStatus.Active;
        builder.CreateProduct("Store A Coat", storeAProduct, price: 40m);

        var storeBProduct = builder.CreateProductRoot("Store B Boot", taxGroup: taxGroup, productType: productType);
        storeBProduct.RootUrl = "store-b-boot";
        storeBProduct.Status = ProductStatus.Active;
        builder.CreateProduct("Store B Boot", storeBProduct, price: 50m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await _multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;
        (await _multiStoreService.SetStoreProductsAsync(defaultStore.Id, true, [storeAProduct.Id])).Success.ShouldBeTrue();

        var wildcardStoreResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "fr",
            DisplayName = "FR Store",
            StoreCurrencyCode = "EUR"
        });
        wildcardStoreResult.Success.ShouldBeTrue();
        var frStore = wildcardStoreResult.ResultObject!;
        (await _multiStoreService.SetStoreDomainsAsync(frStore.Id,
        [
            new StoreDomainInput
            {
                Hostname = "*",
                PathPrefix = "/fr",
                IsPrimary = true
            }
        ])).Success.ShouldBeTrue();
        (await _multiStoreService.SetStoreProductsAsync(frStore.Id, true, [storeBProduct.Id])).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Prime cache in Backoffice "All Stores" scope (sees both products)
        using (_storeContext.BeginAllStoresScope())
        {
            var allSummary = await _sitemapService.GetSitemapSummaryAsync("https://shop.example.com");
            allSummary.IndexedProductCount.ShouldBe(2);
        }

        // 2. Default store public sitemap MUST NOT be poisoned by All Stores cache (must only contain store-a-coat)
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var defaultSitemap = await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
            {
                RequestBaseUrl = "https://shop.example.com"
            });
            defaultSitemap.ShouldNotBeNull();
            defaultSitemap.Xml.ShouldContain("store-a-coat");
            defaultSitemap.Xml.ShouldNotContain("store-b-boot");
        }

        // 3. Wildcard Hostname="*" store preserves its "/fr" PathPrefix
        using (_storeContext.BeginScope(frStore.Id, frStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var frSitemap = await _sitemapService.GetSitemapAsync(new GetProductSitemapParameters
            {
                RequestBaseUrl = "https://eu.example.com"
            });
            frSitemap.ShouldNotBeNull();
            frSitemap.Xml.ShouldContain("https://eu.example.com/fr/store-b-boot");
            frSitemap.Xml.ShouldNotContain("store-a-coat");
        }
    }
}
