using System.Text.Json;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos.Catalog;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Integration tests for UCP v2026-08-25 Catalog capabilities (search_catalog, lookup_catalog, get_product).
/// </summary>
[Collection("Integration Tests")]
public class UcpCatalogTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICommerceProtocolAdapter _adapter;
    private readonly ProtocolSettings _protocolSettings;

    public UcpCatalogTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _adapter = fixture.GetService<ICommerceProtocolAdapter>();
        _protocolSettings = fixture.GetService<IOptions<ProtocolSettings>>().Value;
    }

    [Fact]
    public async Task SearchCatalogAsync_FiltersByQueryAndPrice_AndPaginatesWithCursor()
    {
        await SeedCatalogProductsAsync();
        var agent = CreateAgent();

        var response = await _adapter.SearchCatalogAsync(new UcpCatalogSearchRequestDto
        {
            Query = "Running",
            Filters = new UcpCatalogSearchFiltersDto
            {
                Price = new UcpCatalogPriceFilterDto { Min = 1000, Max = 10000 }
            },
            Pagination = new UcpCatalogPaginationRequestDto { Limit = 1 }
        }, agent);

        response.Success.ShouldBeTrue(response.Error?.Message);
        response.StatusCode.ShouldBe(200);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
        var root = doc.RootElement;
        root.GetProperty("ucp").GetProperty("version").GetString().ShouldBe(ProtocolVersions.CurrentUcpVersion);
        root.GetProperty("products").GetArrayLength().ShouldBe(1);
        root.GetProperty("products")[0].GetProperty("title").GetString()!.ShouldContain("Running");
        root.GetProperty("pagination").GetProperty("has_next_page").GetBoolean().ShouldBeTrue();
        var nextCursor = root.GetProperty("pagination").GetProperty("cursor").GetString();
        nextCursor.ShouldNotBeNullOrWhiteSpace();

        // Fetch page 2 using cursor
        var page2 = await _adapter.SearchCatalogAsync(new UcpCatalogSearchRequestDto
        {
            Query = "Running",
            Pagination = new UcpCatalogPaginationRequestDto { Limit = 1, Cursor = nextCursor }
        }, agent);

        page2.Success.ShouldBeTrue();
        using var page2Doc = JsonDocument.Parse(JsonSerializer.Serialize(page2.Data));
        page2Doc.RootElement.GetProperty("products").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task SearchCatalogAsync_CategoryFilter_GivesFullPagesAndTheRightTotal()
    {
        await SeedCategoriesAsync();

        // Every kind of category that a product is listed under, in any case.
        List<string> categories = ["BAGS", "équipement d'été", "apparel & accessories > jewelry"];
        List<string> titles = [];
        string? cursor = null;
        for (var page = 1; page <= 2; page++)
        {
            var root = await SearchByCategoryAsync(categories, new UcpCatalogPaginationRequestDto { Limit = 2, Cursor = cursor });

            root.GetProperty("pagination").GetProperty("total_count").GetInt32().ShouldBe(3);
            root.GetProperty("products").GetArrayLength().ShouldBe(page == 1 ? 2 : 1);
            root.GetProperty("pagination").GetProperty("has_next_page").GetBoolean().ShouldBe(page == 1);
            cursor = root.GetProperty("pagination").TryGetProperty("cursor", out var next) ? next.GetString() : null;
            titles.AddRange(root.GetProperty("products").EnumerateArray().Select(p => p.GetProperty("title").GetString()!));
        }

        titles.Order().ShouldBe(["City Bag", "Silver Ring", "Sun Tent"]);
    }

    [Theory]
    [InlineData("tr", 1)]
    [InlineData("City", 0)]
    public async Task SearchCatalogAsync_CategoryFilter_IsCombinedWithTheOtherFilters(string query, int expected)
    {
        await SeedCategoriesAsync();

        var root = await SearchByCategoryAsync(["shoe-type"], new UcpCatalogPaginationRequestDto(), query);

        root.GetProperty("pagination").GetProperty("total_count").GetInt32().ShouldBe(expected);
        root.GetProperty("products").GetArrayLength().ShouldBe(expected);
    }

    [Fact]
    public async Task SearchCatalogAsync_UnknownCategory_FindsNothing()
    {
        await SeedCategoriesAsync();

        var root = await SearchByCategoryAsync(["Cars"], new UcpCatalogPaginationRequestDto());

        root.GetProperty("products").GetArrayLength().ShouldBe(0);
        root.GetProperty("pagination").GetProperty("total_count").GetInt32().ShouldBe(0);
        root.GetProperty("pagination").GetProperty("has_next_page").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task SearchCatalogAsync_NextPageWithAnotherLimit_SkipsNoProduct()
    {
        await SeedCategoriesAsync();
        var agent = CreateAgent();
        List<string> titles = [];
        string? cursor = null;
        foreach (var limit in new[] { 2, 5, 5 })
        {
            var response = await _adapter.SearchCatalogAsync(new UcpCatalogSearchRequestDto
            {
                Pagination = new UcpCatalogPaginationRequestDto { Limit = limit, Cursor = cursor }
            }, agent);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
            titles.AddRange(doc.RootElement.GetProperty("products").EnumerateArray().Select(p => p.GetProperty("title").GetString()!));
            cursor = doc.RootElement.GetProperty("pagination").TryGetProperty("cursor", out var next) ? next.GetString() : null;
        }

        titles.Count.ShouldBe(6);
        titles.Distinct().Count().ShouldBe(6);
        cursor.ShouldBeNull();
    }

    private async Task<JsonElement> SearchByCategoryAsync(
        List<string> categories,
        UcpCatalogPaginationRequestDto pagination,
        string? query = null)
    {
        var response = await _adapter.SearchCatalogAsync(new UcpCatalogSearchRequestDto
        {
            Query = query,
            Filters = new UcpCatalogSearchFiltersDto { Categories = categories },
            Pagination = pagination
        }, CreateAgent());
        response.Success.ShouldBeTrue(response.Error?.Message);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Three pairs of shoes, and one product each in a type, a collection and a Google category.
    /// </summary>
    /// <summary>SQL Server takes at most 2,100 parameters in one query.</summary>
    [Fact]
    public async Task SearchCatalogAsync_CategoryWithThousandsOfProducts_IsFound()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var type = builder.CreateProductType("Screws", "screws");
        for (var i = 0; i < 2_500; i++)
        {
            builder.CreateProduct($"SCREW-{i}", builder.CreateProductRoot($"Screw {i}", taxGroup, type), 1m);
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var root = await SearchByCategoryAsync(["Screws"], new UcpCatalogPaginationRequestDto { Limit = 5 });

        root.GetProperty("pagination").GetProperty("total_count").GetInt32().ShouldBe(2_500);
        root.GetProperty("products").GetArrayLength().ShouldBe(5);
    }

    private async Task SeedCategoriesAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var shoes = builder.CreateProductType("Shoes", "shoe-type");
        var bags = builder.CreateProductType("Bags", "bags");
        var summer = builder.CreateProductCollection("Équipement d'Été");

        builder.CreateProduct("CAT-1", builder.CreateProductRoot("Trail Shoes", taxGroup, shoes), 10m);
        builder.CreateProduct("CAT-2", builder.CreateProductRoot("City Bag", taxGroup, bags), 20m);
        builder.CreateProduct("CAT-3", builder.CreateProductRoot("Road Shoes", taxGroup, shoes), 30m);
        var tent = builder.CreateProductRoot("Sun Tent", taxGroup, shoes);
        tent.Collections.Add(summer);
        builder.CreateProduct("CAT-4", tent, 40m);
        builder.CreateProduct("CAT-5", builder.CreateProductRoot("Dance Shoes", taxGroup, shoes), 50m);
        var ring = builder.CreateProductRoot("Silver Ring", taxGroup, shoes);
        ring.GoogleShoppingFeedCategory = "Apparel & Accessories > Jewelry";
        builder.CreateProduct("CAT-6", ring, 60m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task LookupCatalogAsync_CorrelatesIdsAndSkus_AndEnforcesMaxBatchLimit()
    {
        var products = await SeedCatalogProductsAsync();
        var agent = CreateAgent();

        var response = await _adapter.LookupCatalogAsync(new UcpCatalogLookupRequestDto
        {
            Ids = [products[0].Id.ToString(), products[1].Sku!, "non-existent-id"]
        }, agent);

        response.Success.ShouldBeTrue(response.Error?.Message);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
        var root = doc.RootElement;
        root.GetProperty("products").GetArrayLength().ShouldBe(2);
        root.GetProperty("messages").EnumerateArray().Any(m =>
            m.GetProperty("code").GetString() == ProtocolMessageCodes.NotFound &&
            m.GetProperty("content").GetString()!.Contains("non-existent-id")).ShouldBeTrue();

        // Each matched product's variant includes inputs correlation array
        foreach (var prod in root.GetProperty("products").EnumerateArray())
        {
            var firstVariant = prod.GetProperty("variants")[0];
            firstVariant.TryGetProperty("inputs", out var inputs).ShouldBeTrue();
            inputs.GetArrayLength().ShouldBeGreaterThan(0);
        }

        // > 50 IDs rejected with request_too_large
        var oversizedIds = Enumerable.Range(0, 51).Select(i => $"id-{i}").ToList();
        var tooLarge = await _adapter.LookupCatalogAsync(new UcpCatalogLookupRequestDto { Ids = oversizedIds }, agent);
        tooLarge.Success.ShouldBeFalse();
        tooLarge.Error.ShouldNotBeNull().Code.ShouldBe(ProtocolErrorCodes.RequestTooLarge);
    }

    [Fact]
    public async Task GetCatalogProductAsync_ReturnsProductDetail_AndNotFoundForUnknownId()
    {
        var products = await SeedCatalogProductsAsync();
        var agent = CreateAgent();

        var found = await _adapter.GetCatalogProductAsync(new UcpCatalogGetProductRequestDto
        {
            Id = products[0].ProductRootId.ToString()
        }, agent);

        found.Success.ShouldBeTrue(found.Error?.Message);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(found.Data)))
        {
            var root = doc.RootElement;
            root.GetProperty("ucp").GetProperty("status").GetString().ShouldBe("success");
            var productEl = root.GetProperty("product");
            productEl.GetProperty("id").GetString().ShouldBe(products[0].ProductRootId.ToString());
            productEl.GetProperty("title").GetString().ShouldBe("Running Shoes Pro");
            productEl.TryGetProperty("variants", out var variants).ShouldBeTrue();
            variants.GetArrayLength().ShouldBeGreaterThan(0);
        }

        // Per UCP v2026-08-25 catalog/rest.md: missing product returns error_response.json (ucp.status="error", code="not_found")
        var missing = await _adapter.GetCatalogProductAsync(new UcpCatalogGetProductRequestDto
        {
            Id = Guid.NewGuid().ToString()
        }, agent);

        missing.Success.ShouldBeTrue();
        using (var missingDoc = JsonDocument.Parse(JsonSerializer.Serialize(missing.Data)))
        {
            missingDoc.RootElement.GetProperty("ucp").GetProperty("status").GetString().ShouldBe("error");
            missingDoc.RootElement.GetProperty("messages")[0].GetProperty("code").GetString().ShouldBe(ProtocolMessageCodes.NotFound);
        }
    }

    [Fact]
    public async Task SearchCatalogAsync_WhenCapabilityDisabled_ReturnsCapabilityUnsupported()
    {
        var prev = _protocolSettings.Ucp.Capabilities.CatalogSearch;
        _protocolSettings.Ucp.Capabilities.CatalogSearch = false;
        try
        {
            var response = await _adapter.SearchCatalogAsync(new UcpCatalogSearchRequestDto { Query = "Shoes" }, CreateAgent());
            response.Success.ShouldBeFalse();
            response.StatusCode.ShouldBe(400);
            response.Error.ShouldNotBeNull().Code.ShouldBe(ProtocolErrorCodes.CapabilityUnsupported);
        }
        finally
        {
            _protocolSettings.Ucp.Capabilities.CatalogSearch = prev;
        }
    }

    private async Task<List<Product>> SeedCatalogProductsAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 10m);
        var productType = dataBuilder.CreateProductType("Apparel", "apparel");
        var supplier = dataBuilder.CreateSupplier("Catalog Supplier", "CAT");
        var warehouse = dataBuilder.CreateWarehouse("Catalog Warehouse", "US", supplier);
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.CreateShippingOption("Standard", warehouse, 5.00m, 2, 4);

        var root1 = dataBuilder.CreateProductRoot("Running Shoes Pro", taxGroup, productType);
        var p1 = dataBuilder.CreateProduct("RUN-PRO-001", root1, 89.00m);
        dataBuilder.AddWarehouseToProductRoot(root1, warehouse);
        dataBuilder.CreateProductWarehouse(p1, warehouse, stock: 25, trackStock: true);

        var root2 = dataBuilder.CreateProductRoot("Running Socks Pack", taxGroup, productType);
        var p2 = dataBuilder.CreateProduct("RUN-SCK-002", root2, 18.00m);
        dataBuilder.AddWarehouseToProductRoot(root2, warehouse);
        dataBuilder.CreateProductWarehouse(p2, warehouse, stock: 50, trackStock: true);

        var root3 = dataBuilder.CreateProductRoot("Leather Wallet", taxGroup, productType);
        var p3 = dataBuilder.CreateProduct("WLT-LTH-003", root3, 150.00m);
        dataBuilder.AddWarehouseToProductRoot(root3, warehouse);
        dataBuilder.CreateProductWarehouse(p3, warehouse, stock: 10, trackStock: true);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return [p1, p2, p3];
    }

    [Theory]
    [InlineData("stock", true, "in_stock")]
    [InlineData("all reserved", false, "out_of_stock")]
    [InlineData("no record", false, "out_of_stock")]
    [InlineData("untracked", true, "in_stock")]
    [InlineData("backorder", true, "backorder")]
    [InlineData("backorder limit reached", false, "out_of_stock")]
    [InlineData("not for sale", false, "out_of_stock")]
    [InlineData("discontinued", false, "discontinued")]
    public async Task Availability_IsWhatTheShopCanSell_InEveryCatalogRequest(string stock, bool isAvailable, string status)
    {
        var size = new ProductOption { Id = Guid.NewGuid(), Name = "Size", Alias = "size", IsVariant = true };
        size.ProductOptionValues = [new ProductOptionValue { Id = Guid.NewGuid(), Name = "S" }, new ProductOptionValue { Id = Guid.NewGuid(), Name = "M" }];
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "US");
        var root = builder.CreateProductRoot("Shirt");
        root.ProductOptions = [size];
        builder.AddWarehouseToProductRoot(root, warehouse);
        var small = builder.CreateProduct("Shirt S", root, 20m);
        small.VariantOptionsKey = size.ProductOptionValues[0].Id.ToString();
        if (stock != "no record")
        {
            var record = builder.CreateProductWarehouse(
                small, warehouse, stock: 5, trackStock: stock != "untracked", reservedStock: stock is "stock" or "not for sale" or "discontinued" ? 0 : 5);
            record.AllowBackorder = stock.StartsWith("backorder", StringComparison.Ordinal);
            record.BackorderLimit = stock == "backorder limit reached" ? 0 : null;
        }

        small.AvailableForPurchase = stock != "not for sale";
        small.CanPurchase = stock != "discontinued";
        var medium = builder.CreateProduct("Shirt M", root, 20m, isDefault: false);
        medium.VariantOptionsKey = size.ProductOptionValues[1].Id.ToString();
        builder.CreateProductWarehouse(medium, warehouse, stock: 5);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var agent = CreateAgent();

        var search = Read(await _adapter.SearchCatalogAsync(new UcpCatalogSearchRequestDto { Query = "Shirt" }, agent)).GetProperty("products")[0];
        var lookup = Read(await _adapter.LookupCatalogAsync(new UcpCatalogLookupRequestDto { Ids = [small.Id.ToString()] }, agent)).GetProperty("products")[0];
        var product = Read(await _adapter.GetCatalogProductAsync(new UcpCatalogGetProductRequestDto { Id = root.Id.ToString() }, agent)).GetProperty("product");

        foreach (var answer in new[] { search, lookup, product })
        {
            var availability = answer.GetProperty("variants").EnumerateArray()
                .Single(v => v.GetProperty("id").GetString() == small.Id.ToString()).GetProperty("availability");
            availability.GetProperty("available").GetBoolean().ShouldBe(isAvailable);
            availability.GetProperty("status").GetString().ShouldBe(status);
        }

        var values = product.GetProperty("options")[0].GetProperty("values").EnumerateArray()
            .ToDictionary(v => v.GetProperty("label").GetString()!, v => v.GetProperty("available").GetBoolean());
        values["S"].ShouldBe(isAvailable);
        values["M"].ShouldBeTrue();

        static JsonElement Read(ProtocolResponse response)
        {
            response.Success.ShouldBeTrue(response.Error?.Message);
            return JsonSerializer.SerializeToElement(response.Data);
        }
    }

    private static AgentIdentity CreateAgent() => new()
    {
        AgentId = "https://catalog-agent.example.com/profile",
        ProfileUri = "https://catalog-agent.example.com/profile",
        Protocol = ProtocolAliases.Ucp,
        ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
        Capabilities = [UcpCapabilityNames.CatalogSearch, UcpCapabilityNames.CatalogLookup]
    };
}
