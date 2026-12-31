using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Products.Models;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>Review of batch B18, round 1. Same comparison as McpProposalReviewCoverageTests with other data.</summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalRound1Tests(MerchelloHttpFixture site)
{
    private readonly McpProposalReviewHost _host = new(site);

    [Theory]
    [InlineData("update-available")]
    [InlineData("update-stock")]
    [InlineData("bulk-available")]
    [InlineData("bulk-delta")]
    public async Task DefaultVariantSwap_IsShown(string way)
    {
        var (rootId, first, _, warehouseId) = await TwoVariantsAsync();
        var (kind, args) = way switch
        {
            "update-available" => (McpActionKind.UpdateProduct, (object)new { productRootId = rootId, variantUpdates = new[] { new { variantId = first, availableForPurchase = false } } }),
            "update-stock" => (McpActionKind.UpdateProduct, new { productRootId = rootId, variantUpdates = new[] { new { variantId = first, stockUpdates = new[] { new { warehouseId, stock = 0 } } } } }),
            "bulk-available" => (McpActionKind.BulkCatalogUpdate, new { productIds = new[] { first }, availableForPurchase = false }),
            _ => (McpActionKind.BulkCatalogUpdate, new { productIds = new[] { first }, stockAdjustment = new { warehouseId, mode = "delta", quantity = -50 } })
        };
        await ShouldShowAllAsync(kind, args);
    }

    [Fact]
    public async Task NewProductWithVariantOptions_IsShown()
    {
        await TwoVariantsAsync();
        await ShouldShowAllAsync(McpActionKind.CreateProduct, new
        {
            rootName = $"Shirt {Guid.NewGuid():N}",
            sku = "SHIRT-1",
            price = 20m,
            costOfGoods = 4m,
            initialStock = 7,
            options = new[]
            {
                new
                {
                    name = "Size", isVariant = true,
                    values = new[] { new { name = "Small", priceAdjustment = 0m, skuSuffix = "S" }, new { name = "Large", priceAdjustment = 3m, skuSuffix = "L" } }
                }
            }
        });
    }

    [Fact]
    public async Task NewProductWithVariantOptions_GetsTheListedSkuStockAndCost()
    {
        await TwoVariantsAsync();
        var name = $"Shirt {Guid.NewGuid():N}";
        var proposal = await _host.StageAsync(McpActionKind.CreateProduct, new
        {
            rootName = name, sku = "SHIRT-2", gtin = "5012345678900", price = 20m, costOfGoods = 4m, initialStock = 7, canPurchase = false, availableForPurchase = false,
            options = new[] { new { name = "Size", isVariant = true, values = new[] { new { name = "Small" }, new { name = "Large" } } } }
        });
        proposal.Preview!.Changes.Count(c => c.Field == "InitialStock" && c.NewValue == "7").ShouldBe(2);
        proposal.Preview.Changes.Count(c => c.Field == "AvailableForPurchase" && c.NewValue == "false").ShouldBe(2);
        proposal.Preview.Skipped.ShouldContain(s => s.Contains("5012345678900"));
        var result = await _host.ApplyAsync(proposal);
        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
        var saved = await _host.QueryAsync(db => db.Products.Include(p => p.ProductWarehouses).Where(p => p.ProductRoot.RootName == name).ToListAsync());
        saved.Select(p => $"{p.Name} sku={p.Sku} gtin={p.Gtin} price={p.Price:0.##} cost={p.CostOfGoods:0.##} available={p.AvailableForPurchase} can={p.CanPurchase} default={p.Default} stock={string.Join(',', p.ProductWarehouses.Select(w => $"{w.Stock}/{w.TrackStock}"))}")
            .Order()
            .ShouldBe(
            [
                "Large sku=SHIRT-2-LARGE gtin= price=20 cost=4 available=False can=False default=False stock=7/True",
                "Small sku=SHIRT-2-SMALL gtin= price=20 cost=4 available=False can=False default=True stock=7/True"
            ]);
    }

    [Fact]
    public async Task NewProductShownAsNotForSale_IsNotForSale()
    {
        await TwoVariantsAsync();
        var name = $"Shirt {Guid.NewGuid():N}";
        var proposal = await _host.StageAsync(McpActionKind.CreateProduct, new
        {
            rootName = name, price = 20m, trackStock = false, canPurchase = false, availableForPurchase = false,
            options = new[] { new { name = "Size", isVariant = true, values = new[] { new { name = "Small" }, new { name = "Large" } } } }
        });
        proposal.Preview!.Changes.ShouldContain(c => c.Field == "AvailableForPurchase" && c.NewValue == "false");
        proposal.Preview.Changes.ShouldContain(c => c.Field == "CanPurchase" && c.NewValue == "false");
        (await _host.ApplyAsync(proposal)).Succeeded.ShouldBeTrue();
        var saved = await _host.QueryAsync(db => db.Products.Include(p => p.ProductWarehouses).Where(p => p.ProductRoot.RootName == name).ToListAsync());
        saved.Select(p => $"{p.Name} available={p.AvailableForPurchase} can={p.CanPurchase} tracked={string.Join(',', p.ProductWarehouses.Select(w => w.TrackStock))}")
            .ShouldAllBe(t => t.Contains("available=False can=False"));
    }

    [Fact]
    public async Task UnknownWarehouse_IsRefusedWhenStaging_AndAtApproval()
    {
        var (rootId, _, _, warehouseId) = await TwoVariantsAsync();
        var missing = Guid.NewGuid();
        (await _host.RefusedAsync(McpActionKind.UpdateProduct, new { productRootId = rootId, rootUpdates = new { warehouseIds = new[] { missing } } }))
            .ShouldContain(missing.ToString("D"));

        Guid later = default;
        await _host.SeedAsync(data => later = data.CreateWarehouse($"Later {Guid.NewGuid():N}", "GB").Id);
        var staged = await _host.StageAsync(McpActionKind.UpdateProduct, new { productRootId = rootId, rootUpdates = new { warehouseIds = new[] { later } } });
        await _host.QueryAsync(db => db.Warehouses.Where(w => w.Id == later).ExecuteDeleteAsync());
        var applied = await _host.ApplyAsync(staged);

        applied.Succeeded.ShouldBeFalse();
        applied.ErrorMessage!.ShouldContain(later.ToString("D"));
        applied.ErrorMessage!.ShouldContain("Nothing was applied");
        (await _host.QueryAsync(db => db.ProductRootWarehouses.Where(w => w.ProductRootId == rootId).Select(w => w.WarehouseId).SingleAsync())).ShouldBe(warehouseId);
    }

    [Fact]
    public async Task HalfWayFailure_TellsThePersonWhatWasSaved()
    {
        var (rootId, first, second, _) = await TwoVariantsAsync();
        var taken = await _host.QueryAsync(db => db.Products.Where(p => p.Id == second).Select(p => p.Sku).SingleAsync());
        var staged = await _host.StageAsync(McpActionKind.UpdateProduct, new
        {
            productRootId = rootId,
            rootUpdates = new { pageTitle = "Saved title" },
            variantUpdates = new[] { new { variantId = first, sku = taken } }
        });

        var result = await _host.ApplyAsync(staged);

        result.Succeeded.ShouldBeFalse();
        (await _host.QueryAsync(db => db.RootProducts.Where(r => r.Id == rootId).Select(r => r.PageTitle).SingleAsync())).ShouldBe("Saved title");
        result.ErrorMessage!.ShouldContain("were saved");
    }

    [Fact]
    public void ManyLineBreaks_GetAnAlert() =>
        McpProposalValueInspector.Inspect("Mug", "Mug" + new string('\n', 480) + "x").ShouldNotBeEmpty();

    private async Task ShouldShowAllAsync(McpActionKind kind, object args)
    {
        var proposal = await _host.StageAsync(kind, args);
        var before = await DatabaseSnapshot.TakeAsync(site.Services, McpProposalReviewCoverageTests.LogTables);
        var result = await _host.ApplyAsync(proposal);
        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
        var after = await DatabaseSnapshot.TakeAsync(site.Services, McpProposalReviewCoverageTests.LogTables);
        new ShownChanges(proposal.Preview!.Changes, before.NewKeys(after), McpProposalReviewCoverageTests.ChangedRecords(proposal), McpProposalReviewCoverageTests.TechnicalColumns, proposal.StoreId)
            .FindDifferences(before.CompareTo(after, (_, c) => McpProposalReviewCoverageTests.TechnicalColumns.Contains(c)))
            .ShouldBeEmpty($"SHOWN: {string.Join(" | ", proposal.Preview.Changes.Select(c => $"{c.Entity}/{c.Field}: {c.OldValue} -> {c.NewValue} ({c.Note})"))}");
    }

    private async Task<(Guid Root, Guid First, Guid Second, Guid Warehouse)> TwoVariantsAsync()
    {
        (Guid, Guid, Guid, Guid) ids = default;
        await _host.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse($"W {Guid.NewGuid():N}", "GB");
            var root = data.CreateProductRoot($"Mug {Guid.NewGuid():N}");
            var first = data.CreateProduct("Red", root, 10m);
            var second = data.CreateProduct("Blue", root, 12m, isDefault: false);
            data.AddWarehouseToProductRoot(root, warehouse);
            data.CreateProductWarehouse(first, warehouse, 50);
            data.CreateProductWarehouse(second, warehouse, 50);
            ids = (root.Id, first.Id, second.Id, warehouse.Id);
        });
        return ids;
    }
}
