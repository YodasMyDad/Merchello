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
        tooLarge.Error?.Code.ShouldBe(ProtocolErrorCodes.RequestTooLarge);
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
            response.Error?.Code.ShouldBe(ProtocolErrorCodes.CapabilityUnsupported);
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

    private static AgentIdentity CreateAgent() => new()
    {
        AgentId = "https://catalog-agent.example.com/profile",
        ProfileUri = "https://catalog-agent.example.com/profile",
        Protocol = ProtocolAliases.Ucp,
        ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
        Capabilities = [UcpCapabilityNames.CatalogSearch, UcpCapabilityNames.CatalogLookup]
    };
}
