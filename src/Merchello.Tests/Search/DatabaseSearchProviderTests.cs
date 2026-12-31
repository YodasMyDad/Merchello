using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Merchello.Core.Data;

namespace Merchello.Tests.Search;

[Collection("Integration Tests")]
public class DatabaseSearchProviderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DatabaseSearchProviderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task SearchAsync_SqlFilteringPagingPriceSortAndFacets_ReturnExactResults()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Search WH", "US");
        var shoesType = data.CreateProductType("Footwear", "footwear");
        var gearType = data.CreateProductType("Gear", "gear");
        var trailColl = data.CreateProductCollection("Trail");
        var roadColl = data.CreateProductCollection("Road");

        var colorGroup = new ProductFilterGroup { Id = Guid.NewGuid(), Name = "Color", SortOrder = 1 };
        var redFilter = new ProductFilter { Id = Guid.NewGuid(), Name = "Red", ProductFilterGroupId = colorGroup.Id, ParentGroup = colorGroup };
        var blueFilter = new ProductFilter { Id = Guid.NewGuid(), Name = "Blue", ProductFilterGroupId = colorGroup.Id, ParentGroup = colorGroup };
        _fixture.DbContext.ProductFilterGroups.Add(colorGroup);
        _fixture.DbContext.ProductFilters.AddRange(redFilter, blueFilter);

        // Multi-variant product where TWO variants share the same Red filter -> filter facet count must be 1 (distinct per root)
        var alphaRoot = data.CreateProductRoot("Alpha Merino Trail Shoe", productType: shoesType);
        alphaRoot.Description = "Grip sole for technical trail runs";
        alphaRoot.Collections.Add(trailColl);
        var alphaV1 = data.CreateProduct("Alpha Trail 9", alphaRoot, price: 100m, isDefault: true);
        alphaV1.Sku = "TRL-09";
        alphaV1.Filters.Add(redFilter);
        data.CreateProductWarehouse(alphaV1, warehouse, stock: 5, trackStock: true);
        var alphaV2 = data.CreateProduct("Alpha Trail 10", alphaRoot, price: 110m, isDefault: false);
        alphaV2.Sku = "TRL-10";
        alphaV2.Filters.Add(redFilter);
        data.CreateProductWarehouse(alphaV2, warehouse, stock: 5, trackStock: true);

        var betaRoot = data.CreateProductRoot("Beta Road Sock", productType: gearType);
        betaRoot.Collections.Add(roadColl);
        var betaV1 = data.CreateProduct("Beta Road Sock M", betaRoot, price: 9m);
        betaV1.Sku = "SCK-01";
        betaV1.Filters.Add(blueFilter);
        data.CreateProductWarehouse(betaV1, warehouse, stock: 12, trackStock: true);

        var gammaRoot = data.CreateProductRoot("Gamma Hydration Belt", productType: gearType);
        gammaRoot.Collections.Add(trailColl);
        var gammaV1 = data.CreateProduct("Gamma Belt OS", gammaRoot, price: 25m);
        gammaV1.Sku = "BLT-01";
        gammaV1.Filters.Add(redFilter);
        data.CreateProductWarehouse(gammaV1, warehouse, stock: 0, trackStock: true); // Out of stock

        var deltaRoot = data.CreateProductRoot("Delta Carbon Racer", productType: shoesType);
        deltaRoot.Collections.Add(roadColl);
        var deltaV1 = data.CreateProduct("Delta Carbon 10", deltaRoot, price: 200m);
        deltaV1.Sku = "RCR-10";
        data.CreateProductWarehouse(deltaV1, warehouse, stock: 3, trackStock: true);
        foreach (var root in new[] { alphaRoot, betaRoot, gammaRoot, deltaRoot })
        {
            data.AddWarehouseToProductRoot(root, warehouse);
        }

        // Must be excluded: NoIndex and Draft
        var hiddenRoot = data.CreateProductRoot("Alpha Hidden Merino", productType: shoesType);
        hiddenRoot.NoIndex = true;
        data.CreateProduct("Hidden V1", hiddenRoot, price: 50m);

        var draftRoot = data.CreateProductRoot("Alpha Draft Merino", productType: shoesType);
        draftRoot.Status = ProductStatus.Draft;
        data.CreateProduct("Draft V1", draftRoot, price: 50m);

        await data.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var provider = new DatabaseSearchProvider(scopeProvider);

        // 1. Empty query SQL paging + SQL facets
        var emptyPage1 = await provider.SearchAsync(new SearchQuery
        {
            Page = 1,
            PageSize = 2,
            SortBy = "name-asc",
            IncludeFacets = true
        });
        emptyPage1.TotalCount.ShouldBe(4);
        emptyPage1.Hits.Select(h => h.Name).ShouldBe(["Alpha Merino Trail Shoe", "Beta Road Sock"]);

        var typeFacet = emptyPage1.Facets.Single(f => f.Key == "productType");
        typeFacet.Values.Single(v => v.Label == "Footwear").Count.ShouldBe(2);
        typeFacet.Values.Single(v => v.Label == "Gear").Count.ShouldBe(2);

        var collFacet = emptyPage1.Facets.Single(f => f.Key == "collection");
        collFacet.Values.Single(v => v.Label == "Trail").Count.ShouldBe(2);
        collFacet.Values.Single(v => v.Label == "Road").Count.ShouldBe(2);

        var colorFacet = emptyPage1.Facets.Single(f => f.Key == $"filter:{colorGroup.Id}");
        // Alpha (2 Red variants) + Gamma (1 Red variant) = 2 distinct roots (NOT 3!)
        colorFacet.Values.Single(v => v.Label == "Red").Count.ShouldBe(2);
        colorFacet.Values.Single(v => v.Label == "Blue").Count.ShouldBe(1);

        // 2. Price filtering on SQLite (9m must NOT match >= 20m lexicographically!)
        var priceFiltered = await provider.SearchAsync(new SearchQuery
        {
            MinPrice = 20m,
            MaxPrice = 150m,
            SortBy = "price-asc",
            Page = 1,
            PageSize = 10,
            IncludeFacets = false
        });
        priceFiltered.TotalCount.ShouldBe(2);
        priceFiltered.Hits.Select(h => h.MinPrice).ShouldBe([25m, 100m]);

        // 3. Price-desc sorting + paging on SQLite
        var priceDesc = await provider.SearchAsync(new SearchQuery
        {
            SortBy = "price-desc",
            Page = 1,
            PageSize = 2,
            IncludeFacets = false
        });
        priceDesc.TotalCount.ShouldBe(4);
        priceDesc.Hits.Select(h => h.MinPrice).ShouldBe([200m, 100m]);

        // 4. Text search + InStockOnly pushed into SQL
        var textSearch = await provider.SearchAsync(new SearchQuery
        {
            Query = "merino trail",
            InStockOnly = true,
            IncludeFacets = true
        });
        textSearch.TotalCount.ShouldBe(1);
        textSearch.Hits.Single().ProductRootId.ShouldBe(alphaRoot.Id);
        textSearch.Hits.Single().Score.ShouldBeGreaterThan(0);

        // 5. FilterId + InStockOnly excludes out-of-stock Gamma
        var redInStock = await provider.SearchAsync(new SearchQuery
        {
            FilterIds = [redFilter.Id],
            InStockOnly = true,
            IncludeFacets = false
        });
        redInStock.TotalCount.ShouldBe(1);
        redInStock.Hits.Single().ProductRootId.ShouldBe(alphaRoot.Id);
    }

    [Fact]
    public async Task SuggestAsync_WithCulture_JoinsPublishedRootsInSqlAndExcludesNoIndexAndDraft()
    {
        var data = _fixture.CreateDataBuilder();
        var shoesType = data.CreateProductType("Footwear", "footwear");

        var activeRoot = data.CreateProductRoot("Winter Boot", productType: shoesType);
        data.CreateProduct("Winter Boot 42", activeRoot, price: 120m);

        var hiddenRoot = data.CreateProductRoot("Secret Boot", productType: shoesType);
        hiddenRoot.NoIndex = true;
        data.CreateProduct("Secret Boot 42", hiddenRoot, price: 120m);

        var draftRoot = data.CreateProductRoot("Draft Boot", productType: shoesType);
        draftRoot.Status = ProductStatus.Draft;
        data.CreateProduct("Draft Boot 42", draftRoot, price: 120m);

        await data.SaveChangesAsync();

        var localizationService = _fixture.GetService<ICatalogLocalizationService>();
        await localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = activeRoot.Id,
            Culture = "da-DK",
            RootName = "Vinterstoevle"
        });
        await localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = hiddenRoot.Id,
            Culture = "da-DK",
            RootName = "Vinterhemmelighed"
        });
        await localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = draftRoot.Id,
            Culture = "da-DK",
            RootName = "Vinterkladde"
        });

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var provider = new DatabaseSearchProvider(scopeProvider);

        var suggestions = await provider.SuggestAsync("Vinter", maxResults: 8, culture: "da-DK");

        suggestions.Count.ShouldBe(1);
        suggestions[0].ShouldBe("Vinterstoevle");
    }
}
