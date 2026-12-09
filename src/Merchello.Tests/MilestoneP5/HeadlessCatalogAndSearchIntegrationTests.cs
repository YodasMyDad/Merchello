using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP5;

[Collection("Integration Tests")]
public class HeadlessCatalogAndSearchIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public HeadlessCatalogAndSearchIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task SearchProviders_DatabaseAndLucene_ExcludeDraftAndNoIndex_AndSupportFacetsAndSuggestions()
    {
        var data = _fixture.CreateDataBuilder();
        var shoesType = data.CreateProductType("Footwear", "footwear");
        var hatsType = data.CreateProductType("Headwear", "headwear");
        var summerColl = data.CreateProductCollection("Summer");

        var runnerRoot = data.CreateProductRoot("Merino Running Shoe", productType: shoesType);
        runnerRoot.RootUrl = "merino-running-shoe";
        runnerRoot.Description = "Lightweight breathable trail running shoe.";
        runnerRoot.Collections.Add(summerColl);
        var runnerVar = data.CreateProduct("Merino Running Shoe 10", runnerRoot, price: 120m);
        runnerVar.Sku = "SHOE-MER-10";

        var capRoot = data.CreateProductRoot("Merino Wool Cap", productType: hatsType);
        capRoot.RootUrl = "merino-wool-cap";
        var capVar = data.CreateProduct("Merino Wool Cap OS", capRoot, price: 35m);
        capVar.Sku = "CAP-MER-OS";

        var hiddenRoot = data.CreateProductRoot("Merino Secret Prototype", productType: shoesType);
        hiddenRoot.NoIndex = true;
        var hiddenVar = data.CreateProduct("Merino Secret Prototype", hiddenRoot, price: 999m);
        hiddenVar.Sku = "SEC-01";

        var draftRoot = data.CreateProductRoot("Merino Draft Boot", productType: shoesType);
        draftRoot.Status = ProductStatus.Draft;
        var draftVar = data.CreateProduct("Merino Draft Boot", draftRoot, price: 150m);
        draftVar.Sku = "DRAFT-01";

        await data.SaveChangesAsync();

        var manager = _fixture.GetService<ISearchProviderManager>();
        var searchService = _fixture.GetService<IProductSearchService>();

        // 1. Default provider is "database"
        var providers = await manager.GetProvidersAsync();
        providers.Any(p => p.Key == DatabaseSearchProvider.ProviderKey && p.IsActive).ShouldBeTrue();
        providers.Any(p => p.Key == LuceneSearchProvider.ProviderKey).ShouldBeTrue();

        var dbResult = await searchService.SearchAsync(new SearchQuery { Query = "Merino", IncludeFacets = true });
        dbResult.ProviderKey.ShouldBe(DatabaseSearchProvider.ProviderKey);
        dbResult.TotalCount.ShouldBe(2); // Excludes NoIndex & Draft!
        dbResult.Facets.Any(f => f.Key == "productType").ShouldBeTrue();

        var dbSuggestions = await searchService.SuggestAsync("Mer");
        dbSuggestions.Count.ShouldBe(2);

        // 2. Switch active provider to "lucene" (BM25 inverted index)
        (await manager.SetActiveProviderAsync(LuceneSearchProvider.ProviderKey)).ShouldBeTrue();
        await searchService.RebuildIndexAsync();

        var luceneResult = await searchService.SearchAsync(new SearchQuery { Query = "Merino", IncludeFacets = true });
        luceneResult.ProviderKey.ShouldBe(LuceneSearchProvider.ProviderKey);
        luceneResult.TotalCount.ShouldBe(2);
        luceneResult.Hits.Select(h => h.ProductRootId).ShouldContain(runnerRoot.Id);
        luceneResult.Hits.Select(h => h.ProductRootId).ShouldContain(capRoot.Id);
        luceneResult.Hits.Select(h => h.ProductRootId).ShouldNotContain(hiddenRoot.Id);
        luceneResult.Hits.Select(h => h.ProductRootId).ShouldNotContain(draftRoot.Id);

        var luceneStats = await searchService.GetStatsAsync();
        luceneStats.IndexedDocumentCount.ShouldBe(2);

        var luceneSuggestions = await searchService.SuggestAsync("Merino R");
        luceneSuggestions.ShouldContain("Merino Running Shoe");

        // Switch back to database for test isolation
        await manager.SetActiveProviderAsync(DatabaseSearchProvider.ProviderKey);
    }

    [Fact]
    public async Task HeadlessCatalogService_SupportsLocalizationAndOptionalApiKeyAuth()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Blue Winter Jacket");
        root.RootUrl = "blue-winter-jacket";
        root.Description = "Warm insulated jacket.";
        var variant = data.CreateProduct("Blue Jacket L", root, price: 149m);
        variant.Sku = "JKT-BLU-L";
        await data.SaveChangesAsync();

        // Save Danish translation via P4 localization service
        var localizationService = _fixture.GetService<ICatalogLocalizationService>();
        await localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = root.Id,
            Culture = "da-DK",
            RootName = "Blaa Vinterjakke",
            RootUrl = "blaa-vinterjakke",
            Description = "Varm isoleret jakke."
        });

        var catalogService = _fixture.GetService<IStorefrontCatalogService>();

        // Fetch product by localized Danish slug
        var localized = await catalogService.GetProductAsync("blaa-vinterjakke", culture: "da-DK");
        localized.ShouldNotBeNull();
        localized.Id.ShouldBe(root.Id);
        localized.Name.ShouldBe("Blaa Vinterjakke");
        localized.Description.ShouldBe("Varm isoleret jakke.");
        localized.Variants.Single().Id.ShouldBe(variant.Id);
        localized.Variants.Single().Price.ShouldBe(149m);

        // Fetch paginated catalog list
        var page = await catalogService.GetProductsAsync(new CatalogQueryParameters { Page = 1, PageSize = 10 });
        page.TotalItems.ShouldBe(1);
        page.Items.Single().Id.ShouldBe(root.Id);

        // Default store allows anonymous catalog access
        (await catalogService.IsAuthorizedRequestAsync(null)).ShouldBeTrue();

        // Enable HeadlessCatalogRequireApiKey on store -> anonymous rejected, valid API key accepted!
        var store = await _fixture.DbContext.MerchelloStores.FirstOrDefaultAsync();
        if (store == null)
        {
            store = new Merchello.Core.Settings.Models.MerchelloStore
            {
                StoreKey = "default",
                IsDefault = true,
                HeadlessCatalogRequireApiKey = true
            };
            _fixture.DbContext.MerchelloStores.Add(store);
        }
        else
        {
            store.HeadlessCatalogRequireApiKey = true;
        }

        const string plainKey = "mch_test_headless_catalog_key_12345";
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plainKey))).ToLowerInvariant();
        _fixture.DbContext.McpApiKeys.Add(new McpApiKey
        {
            Name = "Headless Frontend",
            KeyPrefix = "mch_test",
            KeyHash = keyHash,
            UserKey = Guid.NewGuid(),
            UserName = "admin"
        });
        await _fixture.DbContext.SaveChangesAsync();

        (await catalogService.IsAuthorizedRequestAsync(null)).ShouldBeFalse();
        (await catalogService.IsAuthorizedRequestAsync("wrong-key")).ShouldBeFalse();
        (await catalogService.IsAuthorizedRequestAsync(plainKey)).ShouldBeTrue();
    }
}
